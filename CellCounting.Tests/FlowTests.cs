using CellCounting.Models;
using CellCounting.Services;
using Xunit;

namespace CellCounting.Tests;

public class FlowTests
{
    /// <summary>길이 length 인 띠에 흩어진 세포들. 화면은 그 일부(폭 w)만 본다.</summary>
    private static List<(double X, double Y)> Stream(int n, double length, double h, int seed)
    {
        var r = new Random(seed);
        return Enumerable.Range(0, n).Select(_ => (r.NextDouble() * length, r.NextDouble() * h)).ToList();
    }

    /// <summary>세포들이 (dx, dy) 만큼 흐른 뒤 화면(w × h)에 보이는 것만 검출된다. 위치는 조금 흔들리고 일부는 검출을 놓친다.</summary>
    private static List<Detection> View(List<(double X, double Y)> cells, double dx, double dy, int w, int h, int seed, double miss = 0.1)
    {
        var r = new Random(seed); var list = new List<Detection>();
        foreach (var (x0, y0) in cells)
        {
            double x = x0 + dx + (r.NextDouble() - 0.5) * 3, y = y0 + dy + (r.NextDouble() - 0.5) * 3;
            if (x < 0 || x >= w || y < 0 || y >= h || r.NextDouble() < miss) continue;
            list.Add(new Detection((float)x - 12, (float)y - 12, (float)x + 12, (float)y + 12, 0, 0.9f));
        }
        return list;
    }

    [Theory]
    [InlineData(600, 0)]      // 가로로 흐른다
    [InlineData(-1400, 4)]    // 반대 방향, 조금 비스듬히, 겹침이 적다
    [InlineData(0, 0)]        // 멈춰 있다
    public void Between_FindsTheCommonShift(double dx, double dy)
    {
        var cells = Stream(600, 8000, 1000, 1).Select(c => (X: c.X - 3000, c.Y)).ToList();
        var a = View(cells, 0, 0, 2448, 1000, 2); var b = View(cells, dx, dy, 2448, 1000, 3);

        var s = FlowEstimator.Between(a, b);

        Assert.NotNull(s);
        Assert.InRange(s!.Dx, dx - 2, dx + 2); Assert.InRange(s.Dy, dy - 2, dy + 2);
        Assert.True(s.Matches >= 20);
        Assert.InRange(s.High - s.Low, 0, 8);          // 모두 같은 속도
    }

    [Fact]
    public void Between_VerticalFlow_AndNoOverlap()
    {
        var cells = Stream(600, 1000, 8000, 4).Select(c => (c.X, Y: c.Y - 3000)).ToList();
        var a = View(cells, 0, 0, 1000, 2448, 5);
        var s = FlowEstimator.Between(a, View(cells, 0, 500, 1000, 2448, 6));
        Assert.NotNull(s); Assert.False(s!.Horizontal); Assert.InRange(s.Dy, 498, 502);

        Assert.Null(FlowEstimator.Between(a, View(cells, 0, 2600, 1000, 2448, 7)));                 // 한 화면 넘게 흘러 같은 세포가 없다
        Assert.Null(FlowEstimator.Between(a, View(Stream(600, 1000, 8000, 8), 0, 0, 1000, 2448, 9))); // 전혀 다른 세포들
        Assert.Null(FlowEstimator.Between(a.Take(3).ToList(), a.Take(3).ToList()));                 // 세포가 너무 적다
    }

    [Fact]
    public void Tracker_GivesTheIntervalWithoutOverlap()
    {
        // 50ms 마다 612px(화면 2448px 의 25%) 흐른다 → 12.24 px/ms → 화면 하나를 지나는 데 200ms
        var cells = Stream(1500, 20000, 1000, 10).Select(c => (X: c.X - 15000, c.Y)).ToList();
        var roi = new PixelRect(0, 0, 2448, 1000); var t = new FlowEstimator.Tracker();
        var fractions = new List<double?>();
        for (var k = 0; k < 12; k++)
            fractions.Add(t.Add(View(cells, k * 612, 0, 2448, 1000, 20 + k), k * 50 + (k % 2 == 0 ? 0 : 3), roi));   // 도착 시각이 ±3ms 흔들린다

        Assert.Null(fractions[0]);                                 // 첫 프레임은 비교할 앞 프레임이 없다
        Assert.All(fractions.Skip(1), f => Assert.InRange(f!.Value, 0.245, 0.255));
        var s = t.Summarize()!;
        Assert.Equal((11, 11), (s.Pairs, s.Measured));
        Assert.InRange(s.SpeedPxPerMs, 12.0, 12.5);
        Assert.InRange(s.RecommendedMs, 196, 204);
        Assert.False(s.Shaky);

        t.Break();                                                 // 프레임을 건너뛰면 그 사이는 재지 않는다
        Assert.Null(t.Add(View(cells, 13 * 612, 0, 2448, 1000, 40), 650, roi));
        Assert.Null(new FlowEstimator.Tracker().Summarize());
    }

    [Fact]
    public void Tracker_ReportsSpeedDifferenceAcrossTheChannel()
    {
        // 가운데가 벽 쪽보다 빠르다: y 에 따라 480~720px(평균 600 의 ±20%)... 허용 범위(±15%) 안의 차이만 잡힌다
        var cells = Stream(900, 12000, 1000, 11).Select(c => (X: c.X - 8000, c.Y)).ToList();
        List<Detection> At(int k, int seed)
        {
            var moved = cells.Select(c => (X: c.X + k * 600 * (0.9 + 0.2 * (1 - Math.Abs(c.Y - 500) / 500)), c.Y)).ToList();
            return View(moved, 0, 0, 2448, 1000, seed);
        }
        var t = new FlowEstimator.Tracker(); var roi = new PixelRect(0, 0, 2448, 1000);
        t.Add(At(0, 1), 0, roi); t.Add(At(1, 2), 100, roi);

        var s = t.Summarize()!;
        Assert.InRange(s.ShiftPx, 540, 660);
        Assert.InRange(s.SpreadPercent, 4, 12);                    // 실제 차이 ±10% 근처
    }
}
