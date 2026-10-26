using CellCounting.Models;
using CellCounting.Services;
using Xunit;

namespace CellCounting.Tests;

public class DetectionAndCountingTests
{
    [Fact]
    public void Nms_KeepsHighestScore_AmongOverlapping_RegardlessOfClass()
    {
        var dets = new List<Detection>
        {
            new(10, 10, 30, 30, ClassId: 0, Score: 0.6f),
            new(11, 11, 31, 31, ClassId: 1, Score: 0.9f),   // 같은 세포, dead 로 더 확신
            new(100, 100, 120, 120, ClassId: 0, Score: 0.5f),
        };
        var kept = OnnxDetector.Nms(dets, 0.5f);
        Assert.Equal(2, kept.Count);
        Assert.Equal(0.9f, kept[0].Score);
        Assert.Equal(1, kept[0].ClassId);
        Assert.Contains(kept, d => d.X1 == 100);
    }

    [Fact]
    public void IoU_IsSymmetric_AndCorrect()
    {
        var a = new Detection(0, 0, 10, 10, 0, 1);
        var b = new Detection(5, 5, 15, 15, 0, 1);
        Assert.Equal(25f / 175f, a.IoU(b), 5);
        Assert.Equal(a.IoU(b), b.IoU(a));
        Assert.Equal(0f, a.IoU(new Detection(20, 20, 30, 30, 0, 1)));
    }

    [Fact]
    public void Count_UsesClassRoles_AndComputesConcentration()
    {
        var classes = LabelClass.DefaultTrypanBlue();
        var cap = new CaptureSettings { MicronsPerPixel = 1.0, ChamberDepthMicrons = 100, DilutionFactor = 2 };
        var dets = new List<Detection>
        {
            new(0, 0, 1, 1, 0, 1), new(0, 0, 1, 1, 0, 1), new(0, 0, 1, 1, 0, 1),   // live ×3
            new(0, 0, 1, 1, 1, 1),                                                 // dead ×1
            new(0, 0, 1, 1, 2, 1), new(0, 0, 1, 1, 3, 1),                          // cluster, debris
        };
        // 프레임 1000×1000 px × 1 µm/px × 100 µm 깊이 = 1e8 µm³ = 0.1 µL
        var r = CountingService.Count(dets, classes, cap, 1000, 1000);

        Assert.Equal(3, r.Live); Assert.Equal(1, r.Dead); Assert.Equal(2, r.Other);
        Assert.Equal(0.75, r.Viability);
        Assert.Equal(0.1, CountingService.FrameVolumeMicroliters(cap, 1000, 1000), 9);
        Assert.Equal(4 / 0.1 * 1000 * 2, r.ConcentrationPerMl, 6);   // 80,000 cells/mL
    }

    [Fact]
    public void Aggregate_SumsCounts_AndAveragesConcentration()
    {
        var frames = new List<CountResult>
        {
            new() { Live = 10, Dead = 0, ConcentrationPerMl = 1e6 },
            new() { Live = 5, Dead = 5, ConcentrationPerMl = 3e6 },
            new() { Live = 1, Dead = 1, ConcentrationPerMl = double.NaN },
        };
        var a = CountingService.Aggregate(frames);
        Assert.Equal(16, a.Live); Assert.Equal(6, a.Dead);
        Assert.Equal(2e6, a.ConcentrationPerMl);
        Assert.Equal(16.0 / 22, a.Viability, 9);
    }

    [Fact]
    public void ResizeRegionToTensor_WritesRgbInChwOrder_AndPadsOutside()
    {
        // 4×4 BGR 버퍼, 색 = R 200, G 100, B 50
        var w = 4; var h = 4;
        var data = new byte[w * h * 3];
        for (var i = 0; i < data.Length; i += 3) { data[i] = 50; data[i + 1] = 100; data[i + 2] = 200; }
        var buf = new ImageUtils.RgbBuffer { Data = data, Width = w, Height = h };

        var size = 8;
        var t = new float[3 * size * size];
        // 4×4 전체를 4×4 로 복사해 (2,2) 위치에 배치 → 나머지는 패딩
        ImageUtils.ResizeRegionToTensor(buf, 0, 0, w, h, t, size, size, 2, 2, 4, 4);

        var plane = size * size;
        int Idx(int c, int y, int x) => c * plane + y * size + x;
        Assert.Equal(200f / 255, t[Idx(0, 3, 3)], 4);   // R
        Assert.Equal(100f / 255, t[Idx(1, 3, 3)], 4);   // G
        Assert.Equal(50f / 255, t[Idx(2, 3, 3)], 4);    // B
        Assert.Equal(114f / 255, t[Idx(0, 0, 0)], 4);   // 패딩
        Assert.Equal(114f / 255, t[Idx(2, 7, 7)], 4);
    }
}
