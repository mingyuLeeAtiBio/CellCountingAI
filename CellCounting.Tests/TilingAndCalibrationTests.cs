using System.IO;
using CellCounting.Models;
using CellCounting.Services;
using Xunit;

namespace CellCounting.Tests;

public class TilingAndCalibrationTests
{
    // ---------- 타일 격자 ----------

    [Fact]
    public void Axis_AlignsLastTileToEnd_AndCoversEverything()
    {
        var xs = Tiling.Axis(2000, 640, 0.2);
        Assert.Equal(0, xs[0]);
        Assert.Equal(2000 - 640, xs[^1]);
        for (var i = 1; i < xs.Count; i++) Assert.InRange(xs[i] - xs[i - 1], 1, 512);   // 겹침 ≥ 20%
        Assert.Equal([0, 512, 1024, 1360], xs);
    }

    [Fact]
    public void Axis_ShorterThanTile_SingleTile()
    {
        Assert.Equal([0], Tiling.Axis(500, 640, 0.2));
        Assert.Equal([0], Tiling.Axis(640, 640, 0.2));
    }

    [Fact]
    public void Grid_TilesAreFullSize_WhenImageIsLarger()
    {
        var g = Tiling.Grid(1300, 700, 640, 0.2);
        Assert.Equal(3 * 2, g.Count);
        Assert.All(g, t => { Assert.Equal(640, t.Width); Assert.Equal(640, t.Height); });
        Assert.Contains(g, t => t.X == 660 && t.Y == 60 && t.Row == 1 && t.Col == 2);
    }

    // ---------- 타일 내보내기 ----------

    [Fact]
    public void Export_WithTiles_WritesTilesAndClipsLabels()
    {
        var dir = TestImages.TempDir();
        var p = new LabelProject();
        var path = TestImages.WriteSolidPng(Path.Combine(dir, "s0", "f0.png"), 1300, 700, (180, 180, 190));
        var item = new ImageItem { Path = path, Width = 1300, Height = 700, SampleId = "s0", Split = "train" };
        item.Boxes.Add(new BoxAnnotation { X = 100, Y = 100, Width = 20, Height = 20, ClassId = 0 });    // 타일 (0,0) 안
        item.Boxes.Add(new BoxAnnotation { X = 630, Y = 100, Width = 30, Height = 20, ClassId = 1 });    // 타일 (0,0) 경계: 10/30 만 보임 → 제외, 타일 (0,1) 에 포함
        p.Images.Add(item);

        var s = YoloExporter.Export(p, Path.Combine(dir, "yolo"), 0.2, tiles: new YoloExporter.TileOptions(640, 0.2, 0.5));

        Assert.Equal(640, s.TileSize);
        Assert.Equal(1, s.SourceImages);
        // 원본이 한 장뿐이면 타일 6개 중 오른쪽 아래 1개를 검증용으로 뗀다
        Assert.True(s.SplitByTile);
        Assert.Equal((5, 1), (s.TrainImages, s.ValImages));
        Assert.True(File.Exists(Path.Combine(dir, "yolo", "images", "val", "f0_r1c2.png")));
        var imgDir = Path.Combine(dir, "yolo", "images", "train");
        Assert.Equal(5, Directory.GetFiles(imgDir, "*.png").Length);
        var (w, h) = ImageUtils.ReadSize(Path.Combine(imgDir, "f0_r0c0.png"));
        Assert.Equal((640, 640), (w, h));

        var l00 = File.ReadAllLines(Path.Combine(dir, "yolo", "labels", "train", "f0_r0c0.txt"));
        Assert.Single(l00);
        Assert.StartsWith("0 ", l00[0]);
        Assert.Equal("0 0.171875 0.171875 0.031250 0.031250", l00[0]);   // cx=110/640, w=20/640

        var l01 = File.ReadAllLines(Path.Combine(dir, "yolo", "labels", "train", "f0_r0c1.txt"));
        Assert.Contains(l01, l => l.StartsWith("1 "));                    // 경계 박스는 다음 타일(512~1152)에 온전히 들어간다
        Assert.DoesNotContain(l01, l => l.StartsWith("0 "));              // 첫 박스(100~120)는 타일 (0,1) 범위(512~) 밖
    }

    [Fact]
    public void Export_WithTiles_SmallImage_IsNotTiled()
    {
        var dir = TestImages.TempDir();
        var p = new LabelProject();
        var path = TestImages.WriteSolidPng(Path.Combine(dir, "a.png"), 300, 200, (180, 180, 190));
        var item = new ImageItem { Path = path, Width = 300, Height = 200, Split = "train" };
        item.Boxes.Add(new BoxAnnotation { X = 10, Y = 10, Width = 20, Height = 20, ClassId = 0 });
        p.Images.Add(item);
        var s = YoloExporter.Export(p, Path.Combine(dir, "yolo"), 0.2, tiles: new YoloExporter.TileOptions(640));
        Assert.Equal(1, s.TrainImages);
        Assert.True(File.Exists(Path.Combine(dir, "yolo", "images", "train", "a.png")));
    }

    [Fact]
    public void Export_AfterAddingSecondImage_GetsValidationImage_AndLeavesNoStaleCopies()
    {
        var dir = TestImages.TempDir(); var outDir = Path.Combine(dir, "yolo");
        var p = new LabelProject();
        void Add(string n)
        {
            var path = TestImages.WriteSolidPng(Path.Combine(dir, n), 1300, 700, (180, 180, 190));
            var item = new ImageItem { Path = path, Width = 1300, Height = 700 };
            item.Boxes.Add(new BoxAnnotation { X = 100, Y = 100, Width = 20, Height = 20, ClassId = 0 });
            p.Images.Add(item);
        }
        Add("a.png");
        YoloExporter.Export(p, outDir, 0.2, tiles: new YoloExporter.TileOptions(640));
        Add("b.png");
        var s = YoloExporter.Export(p, outDir, 0.2, tiles: new YoloExporter.TileOptions(640));

        Assert.False(s.SplitByTile);
        Assert.Equal((6, 6), (s.TrainImages, s.ValImages));
        string[] Names(string split) => Directory.GetFiles(Path.Combine(outDir, "images", split)).Select(f => Path.GetFileName(f)).ToArray();
        Assert.Equal(6, Names("train").Length); Assert.Equal(6, Names("val").Length);
        Assert.Empty(Names("train").Intersect(Names("val")));
    }

    // ---------- 배율 자동 보정 ----------

    [Fact]
    public void EffectiveMicronsPerPixel_UsesChannelHeight_WhenAvailable()
    {
        var cap = new CaptureSettings { MicronsPerPixel = 0.5, ChannelHeightMicrons = 800 };
        Assert.Equal(800.0 / 868, CountingService.EffectiveMicronsPerPixel(cap, 868), 9);
        Assert.True(CountingService.IsAutoCalibrated(cap, 868));
        Assert.Equal(0.5, CountingService.EffectiveMicronsPerPixel(cap, 0));          // 벽 못 찾음 → 수동
        Assert.False(CountingService.IsAutoCalibrated(cap, 0));
        cap.ChannelHeightMicrons = 0;
        Assert.Equal(0.5, CountingService.EffectiveMicronsPerPixel(cap, 868));        // 꺼짐 → 수동
    }

    [Fact]
    public void Count_WithSpan_ScalesVolume()
    {
        var classes = LabelClass.DefaultTrypanBlue();
        var cap = new CaptureSettings { MicronsPerPixel = 1.0, ChannelHeightMicrons = 500, ChamberDepthMicrons = 100, DilutionFactor = 1 };
        var dets = new List<Detection> { new(0, 0, 1, 1, 0, 1), new(0, 0, 1, 1, 1, 1) };
        // 벽 간 1000px = 500µm → 0.5 µm/px → 1000×1000px = 500×500µm → 부피 0.025 µL → 2셀 / 0.025 × 1000 = 80,000
        var r = CountingService.Count(dets, classes, cap, 1000, 1000, channelSpanPx: 1000);
        Assert.Equal(80_000, r.ConcentrationPerMl, 3);
        var manual = CountingService.Count(dets, classes, cap, 1000, 1000);
        Assert.Equal(20_000, manual.ConcentrationPerMl, 3);                               // 1 µm/px → 0.1 µL
    }
}
