using CellCounting.Services;
using Xunit;

namespace CellCounting.Tests;

/// <summary>
/// 위상차 영상의 생/사 규칙: 살아 있는 세포는 어두운 그림자 안에 배경보다 밝은 중심이 있고, 죽은 세포는 전체가 어둡다.
/// 두 종류 모두 배경보다 파랗지 않으므로 색 규칙으로는 구분되지 않는다.
/// </summary>
public class BrightCoreRuleTests
{
    private const int W = 900, H = 500;

    private static ImageUtils.RgbBuffer MakeFrame((int x, int y, bool dead)[] cells)
    {
        var rng = new Random(11);
        var data = new byte[W * H * 3];
        for (var i = 0; i < W * H; i++)
        {
            var n = rng.Next(-2, 3);
            data[i * 3] = (byte)(170 + n); data[i * 3 + 1] = (byte)(110 + n); data[i * 3 + 2] = (byte)(95 + n);
        }
        foreach (var (cx, cy, dead) in cells)
            for (var dy = -16; dy <= 16; dy++)
                for (var dx = -16; dx <= 16; dx++)
                {
                    var dist = Math.Sqrt(dx * dx + dy * dy);
                    if (dist > 16) continue;
                    var o = ((cy + dy) * W + cx + dx) * 3;
                    // 어두운 몸통(배경의 약 65%), 색조는 배경과 같다
                    data[o] = 110; data[o + 1] = 72; data[o + 2] = 62;
                    // 살아 있는 세포만 중심에 밝은 점(배경의 약 150%)
                    if (!dead && dist <= 4) { data[o] = 250; data[o + 1] = 165; data[o + 2] = 142; }
                }
        return new ImageUtils.RgbBuffer { Data = data, Width = W, Height = H };
    }

    private static readonly (int x, int y, bool dead)[] Cells =
    [
        (80, 80, false), (240, 100, true), (400, 70, false), (560, 110, false), (760, 80, true),
        (100, 400, false), (300, 420, true), (520, 400, false), (700, 380, false), (820, 250, true),
    ];

    private static int ClassAt(List<CellCounting.Models.Detection> dets, int x, int y)
        => dets.Where(d => d.X1 <= x && x <= d.X2 && d.Y1 <= y && y <= d.Y2).OrderBy(d => d.Area).Select(d => d.ClassId).DefaultIfEmpty(-1).First();

    [Fact]
    public void BrightCore_SeparatesLiveFromDead()
    {
        var dets = Preprocessor.FindCandidates(MakeFrame(Cells), 32, 4.0, brightCoreMin: 0.06);
        foreach (var (x, y, dead) in Cells)
            Assert.True((dead ? 1 : 0) == ClassAt(dets, x, y), $"세포 ({x},{y}) dead={dead} 인데 class={ClassAt(dets, x, y)}");
    }

    [Fact]
    public void ColorRule_CannotSeparateTheseCells()
    {
        // 색조가 배경과 같으므로 색 규칙은 죽은 세포를 하나도 dead 로 잡지 못한다 → 위상차에는 밝은 중심 규칙이 필요한 이유
        var dets = Preprocessor.FindCandidates(MakeFrame(Cells), 32, 4.0);
        Assert.DoesNotContain(Cells.Where(c => c.dead), c => ClassAt(dets, c.x, c.y) == 1);
    }
}
