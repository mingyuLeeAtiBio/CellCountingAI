using CellCounting.Models;
using CellCounting.Services;
using Xunit;

namespace CellCounting.Tests;

/// <summary>
/// 실제 트리판블루 샘플에서 관찰된 외형을 흉내 낸다:
///  - 배경은 염료 때문에 파랗다(R 낮음).
///  - 산 세포: 어두운 테두리 + 배경보다 어둡지만 회색인 중심(파랑 비율은 배경 이하).
///  - 죽은 세포: 균일하게 남색으로 찬 원(파랑 비율 ↑, R ↓).
///  - 채널 벽 안쪽에 완만한 그림자(밝기 램프)가 있다.
/// </summary>
public class ColorRuleAndWallTests
{
    private const int W = 700, H = 420, WallTop = 100, WallBottom = 320, WallThick = 10, Shadow = 24;
    private static readonly (byte R, byte G, byte B) Bg = (90, 103, 147);   // 샘플 측정값

    private static ImageUtils.RgbBuffer MakeFrame(IEnumerable<(int x, int y, bool dead)> cells)
    {
        var rng = new Random(3);
        var data = new byte[W * H * 3];
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                double r, g, b;
                if ((y >= WallTop - WallThick && y < WallTop) || (y >= WallBottom && y < WallBottom + WallThick)) { r = g = b = 20; }
                else if (y < WallTop || y >= WallBottom) { r = 200; g = 190; b = 185; }
                else
                {
                    // 벽 안쪽 그림자: 벽에서 Shadow px 동안 0.55 → 1.0 으로 밝아진다
                    var dTop = y - WallTop; var dBot = WallBottom - 1 - y;
                    var dist = Math.Min(dTop, dBot);
                    var gain = dist >= Shadow ? 1.0 : 0.55 + 0.45 * dist / Shadow;
                    r = Bg.R * gain; g = Bg.G * gain; b = Bg.B * gain;
                }
                var n = rng.Next(-2, 3);
                var o = (y * W + x) * 3;
                data[o] = (byte)Math.Clamp(b + n, 0, 255); data[o + 1] = (byte)Math.Clamp(g + n, 0, 255); data[o + 2] = (byte)Math.Clamp(r + n, 0, 255);
            }
        foreach (var (cx, cy, dead) in cells)
            for (var dy = -8; dy <= 8; dy++)
                for (var dx = -8; dx <= 8; dx++)
                {
                    var dist = Math.Sqrt(dx * dx + dy * dy);
                    if (dist > 7) continue;
                    var o = ((cy + dy) * W + cx + dx) * 3;
                    if (dead) { data[o] = 150; data[o + 1] = 70; data[o + 2] = 45; }                 // 남색으로 찬 원 (B/(R+G)=1.30, R −50%)
                    else if (dist > 4.5) { data[o] = 70; data[o + 1] = 55; data[o + 2] = 50; }       // 어두운 테두리
                    else { data[o] = 120; data[o + 1] = 95; data[o + 2] = 85; }                    // 회색 중심: 배경보다 어둡지만 파랑 비율은 낮다 (0.67 < 0.76)
                }
        return new ImageUtils.RgbBuffer { Data = data, Width = W, Height = H };
    }

    // ROI 는 벽 그림자 확장 + 여백 28px 뒤 대략 y 150~270 이므로 그 안쪽에 둔다(경계에 닿는 블롭은 제안에서 제외된다)
    private static readonly (int x, int y, bool dead)[] Cells =
    [
        (90, 180, false), (220, 240, true), (350, 200, false), (480, 230, true), (600, 170, false), (160, 245, false),
    ];

    [Fact]
    public void FindCandidates_ColorRule_SeparatesGrayCenterLive_FromBlueFilledDead()
    {
        var img = MakeFrame(Cells);
        var pipe = new PreprocessPipeline(new PreprocessSettings { Background = BackgroundMode.FlatField, CellDiameterPx = 14 });
        var res = pipe.Run(img, null);
        var cands = PreprocessPipeline.FromRoi(Preprocessor.FindCandidates(res.Image, 14, 4.0), res.Roi);

        foreach (var (cx, cy, dead) in Cells)
        {
            var hit = cands.FirstOrDefault(d => d.X1 <= cx && cx <= d.X2 && d.Y1 <= cy && cy <= d.Y2);
            Assert.True(hit.Area > 0, $"세포 ({cx},{cy}) 를 찾아야 한다");
            Assert.True((dead ? 1 : 0) == hit.ClassId, $"세포 ({cx},{cy}) dead={dead} 인데 class={hit.ClassId}");
        }
    }

    [Fact]
    public void FindCandidates_LuminanceFallback_WhenColorDisabled_UsesRingRecovery()
    {
        // 색 규칙을 끄면(무염색/단색 영상용) 중심이 가장 어두운 고리 대비 회복되는지로 판정한다:
        // 어두운 테두리 + 회색 중심 → live, 균일하게 찬 원 → dead
        var img = MakeFrame(Cells);
        var pipe = new PreprocessPipeline(new PreprocessSettings { Background = BackgroundMode.FlatField, CellDiameterPx = 14 });
        var res = pipe.Run(img, null);
        var cands = PreprocessPipeline.FromRoi(Preprocessor.FindCandidates(res.Image, 14, 4.0, deadBlueRatioDelta: 0), res.Roi);
        foreach (var (cx, cy, dead) in Cells)
        {
            var hit = cands.FirstOrDefault(d => d.X1 <= cx && cx <= d.X2 && d.Y1 <= cy && cy <= d.Y2);
            Assert.True(hit.Area > 0, $"세포 ({cx},{cy}) 를 찾아야 한다");
            Assert.True((dead ? 1 : 0) == hit.ClassId, $"세포 ({cx},{cy}) dead={dead} 인데 class={hit.ClassId}");
        }
    }

    [Fact]
    public void DetectChannel_ExtendsPastWallShadow_AndReportsSpan()
    {
        var img = MakeFrame([]);
        var det = Preprocessor.DetectChannel(img, margin: 0);
        Assert.True(det.Found);
        // 그림자(24px)의 대부분을 지나 평탄부 90% 지점까지 들어가야 한다: 0.55+0.45·d/24 ≥ 0.9 → d ≥ 18.7
        Assert.InRange(det.Roi.Y, WallTop + 16, WallTop + Shadow + 2);
        Assert.InRange(det.Roi.Bottom, WallBottom - Shadow - 2, WallBottom - 16);
        Assert.Equal(det.Roi.Height, det.SpanPx);
        Assert.True(det.Horizontal);

        var withMargin = Preprocessor.DetectChannel(img, margin: 28);
        Assert.Equal(det.SpanPx, withMargin.SpanPx);                       // 여백은 span 에 영향 없음
        Assert.Equal(det.Roi.Y + 28, withMargin.Roi.Y);
        Assert.Equal(det.Roi.Height - 56, withMargin.Roi.Height);
    }

    [Fact]
    public void DetectChannel_NoWalls_NotFound_SpanZero()
    {
        var flat = new ImageUtils.RgbBuffer { Data = Enumerable.Repeat((byte)150, W * H * 3).ToArray(), Width = W, Height = H };
        var det = Preprocessor.DetectChannel(flat, 28);
        Assert.False(det.Found);
        Assert.Equal(0, det.SpanPx);
        Assert.Equal(PixelRect.Full(W, H), det.Roi);
    }

    [Fact]
    public void Pipeline_ReportsSpan_EvenWithStoredRoi()
    {
        var img = MakeFrame(Cells);
        var pipe = new PreprocessPipeline(new PreprocessSettings { Background = BackgroundMode.None });
        var stored = new PixelRect(0, 150, W, 100);
        var res = pipe.Run(img, stored);
        Assert.Equal(stored, res.Roi);
        Assert.InRange(res.ChannelSpanPx, WallBottom - WallTop - 2 * Shadow - 4, WallBottom - WallTop - 2 * 16);
        Assert.Equal(0, new PreprocessPipeline(new PreprocessSettings { AutoRoi = false }).Run(img, null).ChannelSpanPx);
    }
}
