using CellCounting.Models;
using CellCounting.Services;
using Xunit;

namespace CellCounting.Tests;

/// <summary>
/// 후보 박스의 세포 크기 자동 추정과 인접 세포 분리. 실제 샘플에서 지름 설정(20px)보다 큰 세포(박스 ≈50px)가
/// 전부 cluster 로 분류되고, 가까이 있는 세포들이 한 덩어리로 합쳐지던 문제를 재현한다.
/// </summary>
public class CandidateSplitTests
{
    private const int W = 900, H = 500, R = 13;   // 세포 반지름 13px → 박스 약 26px

    private static ImageUtils.RgbBuffer MakeFrame(IEnumerable<(int x, int y)> cells)
    {
        var rng = new Random(5);
        var data = new byte[W * H * 3];
        for (var i = 0; i < W * H; i++)
        {
            var n = rng.Next(-2, 3);
            data[i * 3] = (byte)(147 + n); data[i * 3 + 1] = (byte)(103 + n); data[i * 3 + 2] = (byte)(90 + n);
        }
        foreach (var (cx, cy) in cells)
            for (var dy = -R; dy <= R; dy++)
                for (var dx = -R; dx <= R; dx++)
                {
                    var dist = Math.Sqrt(dx * dx + dy * dy);
                    if (dist > R) continue;
                    var o = ((cy + dy) * W + cx + dx) * 3;
                    if (dist > R - 4) { data[o] = 70; data[o + 1] = 55; data[o + 2] = 50; }     // 어두운 테두리
                    else { data[o] = 125; data[o + 1] = 98; data[o + 2] = 88; }                // 회색 중심
                }
        return new ImageUtils.RgbBuffer { Data = data, Width = W, Height = H };
    }

    // 떨어진 세포 8개 + 거의 붙은 쌍 2개(중심 간격 30px, 테두리 사이 4px)
    private static readonly (int x, int y)[] Singles =
        [(80, 80), (220, 90), (380, 70), (560, 100), (760, 80), (100, 400), (300, 420), (520, 410)];
    private static readonly (int x, int y)[] Pairs = [(200, 250), (230, 250), (600, 250), (600, 280)];

    private static Detection? BoxAt(List<Detection> dets, int x, int y)
    {
        // 그 점을 포함하는 가장 작은 박스
        var hits = dets.Where(d => d.X1 <= x && x <= d.X2 && d.Y1 <= y && y <= d.Y2).OrderBy(d => d.Area).ToList();
        return hits.Count > 0 ? hits[0] : null;
    }

    [Fact]
    public void WrongDiameter_DoesNotTurnSingleCellsIntoClusters()
    {
        var img = MakeFrame(Singles);
        // 지름을 10px 로 잘못 설정: 예전 규칙이면 26px 박스는 1.8×10 을 넘어 전부 cluster
        var dets = Preprocessor.FindCandidates(img, 10, 4.0, out var info);

        Assert.True(info.AutoSize);
        Assert.InRange(info.CellSizePx, 20, 34);
        Assert.DoesNotContain(dets, d => d.ClassId == 2);
        foreach (var (x, y) in Singles)
        {
            var b = BoxAt(dets, x, y);
            Assert.True(b.HasValue, $"세포 ({x},{y}) 를 찾아야 한다");
            Assert.Equal(0, b!.Value.ClassId);
        }
    }

    [Fact]
    public void AdjacentCells_AreSplitIntoSeparateBoxes_NotOneCluster()
    {
        var img = MakeFrame(Singles.Concat(Pairs));
        var dets = Preprocessor.FindCandidates(img, 26, 4.0, out var info);

        Assert.True(info.Split >= 2, $"붙은 쌍 2개를 분리해야 한다 (분리 {info.Split})");
        Assert.DoesNotContain(dets, d => d.ClassId == 2);
        var boxes = Pairs.Select(p => BoxAt(dets, p.x, p.y)).ToList();
        var dump = $"size {info.CellSizePx} auto {info.AutoSize} split {info.Split} | " + string.Join(" ", dets.Select(d => $"[{d.ClassId}:{d.X1:F0},{d.Y1:F0},{d.X2:F0},{d.Y2:F0}]"));
        Assert.True(boxes.All(b => b.HasValue), dump);
        Assert.Equal(4, boxes.Select(b => b!.Value).Distinct().Count());           // 세포마다 서로 다른 박스
        Assert.All(boxes, b => Assert.InRange(Math.Max(b!.Value.Width, b.Value.Height), 18, 44));   // 두 세포를 덮는 큰 박스가 아니다
    }

    [Fact]
    public void FewBlobs_FallsBackToConfiguredDiameter()
    {
        var img = MakeFrame(Singles.Take(3));
        Preprocessor.FindCandidates(img, 26, 4.0, out var info);
        Assert.False(info.AutoSize);
        Assert.Equal(26, info.CellSizePx);
    }

    [Fact]
    public void MinMaxSize_LimitsCandidates_ByShownBoxSize()
    {
        // 세포(박스 약 33px) 8개 + 작은 점(약 19px) 2개 + 큰 얼룩(약 70px) 1개
        var img = MakeFrame(Singles);
        void Blob(int cx, int cy, int r)
        {
            for (var dy = -r; dy <= r; dy++)
                for (var dx = -r; dx <= r; dx++)
                    if (dx * dx + dy * dy <= r * r) { var o = ((cy + dy) * W + cx + dx) * 3; img.Data[o] = 70; img.Data[o + 1] = 55; img.Data[o + 2] = 50; }
        }
        Blob(450, 250, 6); Blob(700, 250, 6); Blob(820, 420, 32);

        static double Side(Detection d) => Math.Max(d.Width, d.Height);
        var all = Preprocessor.FindCandidates(img, 26, 4.0);
        Assert.True(all.Any(d => Side(d) < 24) && all.Any(d => Side(d) > 60), "sizes: " + string.Join(",", all.Select(d => Side(d).ToString("F0"))));

        var limited = Preprocessor.FindCandidates(img, 26, 4.0, minSizePx: 24, maxSizePx: 50);
        Assert.All(limited, d => Assert.InRange(Side(d), 24, 50));
        Assert.Equal(Singles.Length, limited.Count);                 // 세포 8개만 남는다
        foreach (var (x, y) in Singles) Assert.True(BoxAt(limited, x, y).HasValue, $"세포 ({x},{y}) 는 남아야 한다");

        // 한쪽만 지정할 수도 있다
        Assert.DoesNotContain(Preprocessor.FindCandidates(img, 26, 4.0, minSizePx: 24), d => Side(d) < 24);
        Assert.DoesNotContain(Preprocessor.FindCandidates(img, 26, 4.0, maxSizePx: 50), d => Side(d) > 50);
    }
}
