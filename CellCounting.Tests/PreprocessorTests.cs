using System.IO;
using CellCounting.Models;
using CellCounting.Services;
using Xunit;

namespace CellCounting.Tests;

/// <summary>
/// 샘플 사진을 흉내 낸 합성 프레임: 위/아래 연한 배경, 어두운 채널 벽 두 줄, 파란 채널 내부에 조명 기울기,
/// 밝은 링의 살아있는 세포와 진한 파란 점의 죽은 세포.
/// </summary>
public class PreprocessorTests
{
    private const int W = 600, H = 400, WallTop = 100, WallBottom = 300, WallThick = 8;

    private static ImageUtils.RgbBuffer MakeFrame(IEnumerable<(int x, int y, bool dead)> cells, int seed = 1)
    {
        var rng = new Random(seed);
        var data = new byte[W * H * 3];
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                byte r, g, b;
                var inWallTop = y >= WallTop - WallThick && y < WallTop;
                var inWallBottom = y >= WallBottom && y < WallBottom + WallThick;
                if (inWallTop || inWallBottom) { r = g = b = 25; }
                else if (y < WallTop || y >= WallBottom) { r = 235; g = 230; b = 225; }
                else
                {
                    // 파란 채널 내부 + 좌→우 조명 기울기(0.75~1.15)
                    var gain = 0.75 + 0.4 * x / W;
                    r = (byte)Math.Clamp(130 * gain, 0, 255); g = (byte)Math.Clamp(140 * gain, 0, 255); b = (byte)Math.Clamp(200 * gain, 0, 255);
                }
                var n = rng.Next(-3, 4);
                var o = (y * W + x) * 3;
                data[o] = (byte)Math.Clamp(b + n, 0, 255); data[o + 1] = (byte)Math.Clamp(g + n, 0, 255); data[o + 2] = (byte)Math.Clamp(r + n, 0, 255);
            }
        foreach (var (cx, cy, dead) in cells)
        {
            for (var dy = -10; dy <= 10; dy++)
                for (var dx = -10; dx <= 10; dx++)
                {
                    var dist = Math.Sqrt(dx * dx + dy * dy);
                    if (dist > 9) continue;
                    var x = cx + dx; var y = cy + dy;
                    if (x < 0 || x >= W || y < 0 || y >= H) continue;
                    var o = (y * W + x) * 3;
                    if (dead) { data[o] = 120; data[o + 1] = 40; data[o + 2] = 30; }                 // 진한 파랑
                    else if (dist > 6.5) { data[o] = 60; data[o + 1] = 60; data[o + 2] = 60; }       // 어두운 테두리
                    else { data[o] = 235; data[o + 1] = 230; data[o + 2] = 225; }                   // 밝은 중심
                }
        }
        return new ImageUtils.RgbBuffer { Data = data, Width = W, Height = H };
    }

    private static readonly (int x, int y, bool dead)[] Cells =
    [
        (80, 150, false), (200, 220, false), (330, 180, true), (450, 260, false), (520, 140, true), (150, 255, false),
    ];

    [Fact]
    public void DetectChannelRoi_FindsWalls_AndAppliesMargin()
    {
        var img = MakeFrame(Cells);
        var roi = Preprocessor.DetectChannelRoi(img, margin: 12);
        Assert.Equal(0, roi.X); Assert.Equal(W, roi.Width);
        Assert.InRange(roi.Y, WallTop + 10, WallTop + 16);
        Assert.InRange(roi.Bottom, WallBottom - 16, WallBottom - 10);
    }

    [Fact]
    public void DetectChannelRoi_NoWalls_ReturnsFull()
    {
        var flat = new ImageUtils.RgbBuffer { Data = Enumerable.Repeat((byte)150, W * H * 3).ToArray(), Width = W, Height = H };
        Assert.Equal(PixelRect.Full(W, H), Preprocessor.DetectChannelRoi(flat, 12));
    }

    [Fact]
    public void FlatField_RemovesIlluminationGradient()
    {
        var img = MakeFrame([]);
        var roi = Preprocessor.DetectChannelRoi(img, 12);
        var crop = ImageUtils.Crop(img, roi.X, roi.Y, roi.Width, roi.Height);
        var corrected = Preprocessor.Correct(crop, Preprocessor.EstimateBackgroundFlat(crop, 20));

        static double LeftRightDiff(ImageUtils.RgbBuffer b)
        {
            double l = 0, r = 0; var n = 0;
            for (var y = 0; y < b.Height; y++)
                for (var x = 0; x < 50; x++)
                {
                    l += b.Data[(y * b.Width + x) * 3 + 1]; r += b.Data[(y * b.Width + b.Width - 1 - x) * 3 + 1]; n++;
                }
            return Math.Abs(l - r) / n;
        }
        Assert.True(LeftRightDiff(crop) > 30, "원본에는 기울기가 있어야 한다");
        Assert.True(LeftRightDiff(corrected) < 4, $"보정 후 좌우 차이가 작아야 한다: {LeftRightDiff(corrected)}");
    }

    [Fact]
    public void SampleMedian_RemovesCells_FromBackground()
    {
        // 프레임마다 세포 위치가 다르면 중앙값에는 세포가 남지 않는다
        var frames = Enumerable.Range(0, 5).Select(k => MakeFrame([(100 + 80 * k, 200, k % 2 == 0)], seed: k)).ToList();
        var bg = Preprocessor.EstimateBackgroundMedian(frames, 20);
        var o = (200 * W + 100) * 3;   // 0번 프레임의 세포 위치: 배경값(파란 채널 내부)이어야 한다
        Assert.InRange(bg.Data[o], 150, 200);
    }

    [Fact]
    public void FindCandidates_FindsCells_AndSeparatesDeadByDarkCenter()
    {
        var img = MakeFrame(Cells);
        var pipe = new PreprocessPipeline(new PreprocessSettings { RoiMarginPx = 12, Background = BackgroundMode.FlatField, CellDiameterPx = 18 });
        var res = pipe.Run(img, null);
        var cands = PreprocessPipeline.FromRoi(Preprocessor.FindCandidates(res.Image, 18, 4.0), res.Roi);

        Assert.InRange(cands.Count, Cells.Length, Cells.Length + 2);
        foreach (var (cx, cy, dead) in Cells)
        {
            var hit = cands.FirstOrDefault(d => d.X1 <= cx && cx <= d.X2 && d.Y1 <= cy && cy <= d.Y2);
            Assert.True(hit.Area > 0, $"세포 ({cx},{cy}) 를 찾아야 한다");
            var all = string.Join(" | ", cands.Select(c => $"{c.ClassId}:{c.X1},{c.Y1},{c.X2},{c.Y2}"));
            Assert.True((dead ? 1 : 0) == hit.ClassId, $"세포 ({cx},{cy}) dead={dead} 인데 class={hit.ClassId} box={hit.X1},{hit.Y1},{hit.X2},{hit.Y2}. 모든 후보: {all}");
            Assert.InRange(hit.Width, 14, 30);
        }
    }

    [Fact]
    public void Pipeline_Disabled_ReturnsRawAndFullRoi()
    {
        var img = MakeFrame(Cells);
        var res = new PreprocessPipeline(new PreprocessSettings { Enabled = false }).Run(img, null);
        Assert.Same(img, res.Image);
        Assert.Equal(PixelRect.Full(W, H), res.Roi);
    }

    [Fact]
    public void ToRoi_ShiftsAndClips_DropsOutside()
    {
        var roi = new PixelRect(10, 20, 100, 50);
        Assert.Equal((5.0, 5.0, 10.0, 10.0), PreprocessPipeline.ToRoi(15, 25, 10, 10, roi)!.Value);
        Assert.Equal((0.0, 0.0, 5.0, 5.0), PreprocessPipeline.ToRoi(5, 15, 10, 10, roi)!.Value);   // 잘림
        Assert.Null(PreprocessPipeline.ToRoi(200, 200, 10, 10, roi));
    }

    [Fact]
    public void Export_WithTransform_WritesPngAndRoiRelativeLabels()
    {
        var dir = TestImages.TempDir();
        var p = new LabelProject();
        p.Preprocess.RoiMarginPx = 12;   // 기본 여백(28)이 바뀌어도 이 테스트의 기대값은 12px 기준
        var path = Path.Combine(dir, "s0", "f0.png");
        ImageUtils.SavePng(MakeFrame(Cells), path);
        var item = new ImageItem { Path = path, Width = W, Height = H, SampleId = "s0", Split = "train" };
        item.Boxes.Add(new BoxAnnotation { X = 70, Y = 140, Width = 20, Height = 20, ClassId = 0 });   // ROI 안
        item.Boxes.Add(new BoxAnnotation { X = 10, Y = 10, Width = 20, Height = 20, ClassId = 1 });    // ROI 밖(벽 위) → 제외
        p.Images.Add(item);
        var pipe = new PreprocessPipeline(p.Preprocess);

        var s = YoloExporter.Export(p, Path.Combine(dir, "yolo"), 0.2, transform: img =>
        {
            var raw = ImageUtils.ToBgr24(ImageUtils.LoadBitmap(img.Path));
            var r = pipe.Run(raw, null);
            return new YoloExporter.ExportImage(r.Image, r.Roi);
        });

        Assert.Equal(1, s.TrainBoxes);
        var outImg = Path.Combine(dir, "yolo", "images", "train", "f0.png");
        Assert.True(File.Exists(outImg));
        var (w, h) = ImageUtils.ReadSize(outImg);
        Assert.Equal(W, w); Assert.InRange(h, 160, 180);   // 벽 사이(200) - 여백 2×12 ≈ 176
        var line = File.ReadAllLines(Path.Combine(dir, "yolo", "labels", "train", "f0.txt")).Single();
        var parts = line.Split(' ');
        Assert.Equal("0", parts[0]);
        Assert.Equal(80.0 / W, double.Parse(parts[1]), 3);                  // cx 는 x 방향 크롭이 없으므로 그대로
        Assert.InRange(double.Parse(parts[2]), (150.0 - 116) / h - 0.02, (150.0 - 108) / h + 0.02);   // cy 는 ROI.Y 만큼 이동
    }

    [Fact]
    public void ProjectStore_RoundTrips_PreprocessAndRoi()
    {
        var dir = TestImages.TempDir();
        var img = TestImages.WriteSolidPng(Path.Combine(dir, "a.png"), 32, 32, (100, 100, 100));
        var p = new LabelProject();
        p.Preprocess.Background = BackgroundMode.SampleMedian; p.Preprocess.RoiMarginPx = 7; p.Preprocess.ContrastGain = 3;
        p.Images.Add(new ImageItem { Path = img, Width = 32, Height = 32, Roi = new PixelRect(1, 2, 30, 20) });
        var file = Path.Combine(dir, "project.json");
        ProjectStore.Save(p, file);
        var q = ProjectStore.Load(file);
        Assert.Equal(BackgroundMode.SampleMedian, q.Preprocess.Background);
        Assert.Equal(7, q.Preprocess.RoiMarginPx);
        Assert.Equal(3, q.Preprocess.ContrastGain);
        Assert.Equal(new PixelRect(1, 2, 30, 20), q.Images[0].Roi);
    }
}
