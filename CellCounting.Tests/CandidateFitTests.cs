using CellCounting.Services;
using Xunit;

namespace CellCounting.Tests;

/// <summary>후보 박스가 세포 윤곽에 딱 맞는지: 주변 번짐, 밝은 헤일로, 옅은 세포에서도 실제 지름과 거의 같아야 한다.</summary>
public class CandidateFitTests
{
    private const int W = 900, H = 500;
    private static readonly (int x, int y, int r)[] Cells =
        [(80, 80, 12), (220, 90, 15), (380, 70, 13), (560, 100, 17), (760, 80, 12), (100, 400, 14), (300, 420, 16), (520, 410, 13), (700, 380, 15), (450, 250, 14)];

    /// <summary>outer 는 세포 경계 바로 바깥의 밝기 편차(번짐 또는 헤일로)로, outerPx 에 걸쳐 0 으로 줄어든다.</summary>
    private static ImageUtils.RgbBuffer Make(double body, double core, double outer, int outerPx)
    {
        var rng = new Random(7); var data = new byte[W * H * 3];
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                double v = 160;
                foreach (var (cx, cy, r) in Cells)
                {
                    var dist = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                    if (dist <= r * 0.4) v += core; else if (dist <= r) v += body; else if (dist <= r + outerPx) v += outer * (1 - (dist - r) / outerPx);
                }
                for (var c = 0; c < 3; c++) data[(y * W + x) * 3 + c] = (byte)Math.Clamp(v + rng.Next(-2, 3), 0, 255);
            }
        return new ImageUtils.RgbBuffer { Data = data, Width = W, Height = H };
    }

    [Theory]
    [InlineData(-70, -70, 0, 1)]      // 어두운 세포
    [InlineData(-70, 70, 0, 1)]       // 어두운 테두리 + 밝은 중심
    [InlineData(-70, -70, -25, 8)]    // 흐린 번짐
    [InlineData(-70, 70, 45, 5)]      // 위상차의 밝은 헤일로
    [InlineData(-20, -20, 0, 1)]      // 옅은 세포
    [InlineData(60, 60, 0, 1)]        // 밝은 세포
    public void Box_MatchesCellOutline(double body, double core, double outer, int outerPx)
    {
        var dets = Preprocessor.FindCandidates(Make(body, core, outer, outerPx), 28, 4.0);
        foreach (var (x, y, r) in Cells)
        {
            var d = Assert.Single(dets, b => b.X1 <= x && x <= b.X2 && b.Y1 <= y && y <= b.Y2);
            var msg = $"반지름 {r} 세포 ({x},{y}) → [{d.X1 - x:F0},{d.Y1 - y:F0},{d.X2 - x:F0},{d.Y2 - y:F0}]";
            foreach (var side in new[] { x - d.X1, y - d.Y1, d.X2 - x, d.Y2 - y }) Assert.True(side >= r - 1 && side <= r + 3, msg);
        }
    }

    /// <summary>실제 샘플 모양: 어두운 중심 + 밝은 고리, 아래로 치우친 넓고 진한 그림자(세포의 약 2배). 그림자는 박스에 들어가면 안 된다.</summary>
    [Fact]
    public void Box_IgnoresWideShadowAroundCell()
    {
        var rng = new Random(9); var data = new byte[W * H * 3]; const int r = 8;
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                double v = 94;
                foreach (var (cx, cy, _) in Cells)
                {
                    var s = ((x - cx - 2) * (x - cx - 2) + (y - cy - 4) * (y - cy - 4)) / (2.0 * 9 * 9); if (s < 8) v -= 48 * Math.Exp(-s);
                }
                foreach (var (cx, cy, _) in Cells)
                {
                    var dist = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                    if (dist <= 3) v = 12; else if (dist <= r) v = 122;
                }
                for (var c = 0; c < 3; c++) data[(y * W + x) * 3 + c] = (byte)Math.Clamp(v + rng.Next(-3, 4), 0, 255);
            }
        var dets = Preprocessor.FindCandidates(new ImageUtils.RgbBuffer { Data = data, Width = W, Height = H }, 20, 4.0);
        foreach (var (x, y, _) in Cells)
        {
            var d = Assert.Single(dets, b => b.X1 <= x && x <= b.X2 && b.Y1 <= y && y <= b.Y2);
            var msg = $"세포 ({x},{y}) → [{d.X1 - x:F0},{d.Y1 - y:F0},{d.X2 - x:F0},{d.Y2 - y:F0}]";
            foreach (var side in new[] { x - d.X1, y - d.Y1, d.X2 - x, d.Y2 - y }) Assert.True(side >= r - 1 && side <= r + 4, msg);
        }
    }

    [Fact]
    public void Padding_GrowsOrShrinksEverySide()
    {
        var img = Make(-70, -70, 0, 1);
        var zero = Preprocessor.FindCandidates(img, 28, 4.0, paddingPx: 0);
        foreach (var pad in new[] { 4, -2 })
            Assert.Equal(zero.Select(d => (d.X1 - pad, d.Y1 - pad, d.X2 + pad, d.Y2 + pad)), Preprocessor.FindCandidates(img, 28, 4.0, paddingPx: pad).Select(d => (d.X1, d.Y1, d.X2, d.Y2)));
        Assert.All(Preprocessor.FindCandidates(img, 28, 4.0, paddingPx: -100), d => Assert.True(d.Width >= 3 && d.Height >= 3));
    }
}
