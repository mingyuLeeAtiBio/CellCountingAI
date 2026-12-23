using CellCounting.Models;

namespace CellCounting.Services;

/// <summary>
/// 연속한 두 프레임의 검출 결과에서 세포들이 함께 이동한 거리를 잰다(유속 측정).
/// 세포를 하나씩 추적하지 않는다. 두 프레임의 세포 중심끼리 만들 수 있는 모든 쌍의 위치 차이를 모으면,
/// 실제로 같은 세포인 쌍은 모두 비슷한 차이를 가지므로 그 값에 몰린다. 그 봉우리가 프레임 사이 이동량이다.
/// 두 프레임에 같은 세포가 어느 정도 겹쳐 찍혀 있어야 잴 수 있다.
/// </summary>
public static class FlowEstimator
{
    private const int Bin = 16;                // 표를 모으는 칸 크기(px)
    private const double CrossTolerance = 8;   // 흐름에 수직인 방향으로 허용하는 어긋남(px)
    private const double AlongTolerance = 0.2; // 흐름 방향으로 허용하는 속도 차이(이동량 대비). 채널 가운데와 벽 쪽은 속도가 다르다.
    /// <summary>같은 세포로 맞춰진 쌍이 최소 이만큼 있어야 믿는다.</summary>
    public const int MinMatches = 4;

    /// <summary>프레임 사이 이동. Dx, Dy: 대표 이동량(px). Matches: 같은 세포로 맞춰진 수. Low, High: 세포별 이동 거리의 10%·90% 지점(px).</summary>
    public sealed record Shift(double Dx, double Dy, int Matches, double Low, double High)
    {
        public double Length => Math.Sqrt(Dx * Dx + Dy * Dy);
        /// <summary>흐름이 가로 방향인가.</summary>
        public bool Horizontal => Math.Abs(Dx) >= Math.Abs(Dy);
    }

    /// <summary>before → after 사이의 이동. 겹치는 세포가 모자라거나 봉우리가 뚜렷하지 않으면 null.</summary>
    public static Shift? Between(IReadOnlyList<Detection> before, IReadOnlyList<Detection> after)
    {
        int na = before.Count, nb = after.Count;
        if (na < MinMatches || nb < MinMatches) return null;
        var ax = new double[na]; var ay = new double[na]; var bx = new double[nb]; var by = new double[nb];
        for (var i = 0; i < na; i++) { ax[i] = (before[i].X1 + before[i].X2) / 2; ay[i] = (before[i].Y1 + before[i].Y2) / 2; }
        for (var j = 0; j < nb; j++) { bx[j] = (after[j].X1 + after[j].X2) / 2; by[j] = (after[j].Y1 + after[j].Y2) / 2; }

        // 1) 모든 쌍의 위치 차이를 칸에 모은다
        var votes = new Dictionary<(int, int), int>(na * nb);
        for (var i = 0; i < na; i++)
            for (var j = 0; j < nb; j++)
            {
                var key = ((int)Math.Floor((bx[j] - ax[i]) / Bin), (int)Math.Floor((by[j] - ay[i]) / Bin));
                votes[key] = votes.GetValueOrDefault(key) + 1;
            }
        // 2) 이웃 칸까지 더한 값이 가장 큰 칸 = 봉우리. 두 번째 봉우리(떨어진 곳)가 비슷하게 크면 믿지 않는다.
        int Around((int X, int Y) k)
        {
            var sum = 0;
            for (var dx = -1; dx <= 1; dx++) for (var dy = -1; dy <= 1; dy++) sum += votes.GetValueOrDefault((k.X + dx, k.Y + dy));
            return sum;
        }
        (int X, int Y) best = default; int bestSum = 0;
        foreach (var k in votes.Keys) { var s = Around(k); if (s > bestSum) { bestSum = s; best = k; } }
        double cx = (best.X + 0.5) * Bin, cy = (best.Y + 0.5) * Bin;
        // 속도 차이 때문에 봉우리는 흐름 방향으로 퍼진다. 그 범위 밖에서 두 번째 봉우리를 찾는다.
        var apart = Math.Max(3, (int)Math.Ceiling(Math.Sqrt(cx * cx + cy * cy) * AlongTolerance / Bin) + 1);
        var second = 0;
        foreach (var k in votes.Keys)
            if (Math.Abs(k.Item1 - best.X) > apart || Math.Abs(k.Item2 - best.Y) > apart) second = Math.Max(second, Around(k));
        if (bestSum < MinMatches || second * 10 > bestSum * 6) return null;

        // 3) 세포별로 짝을 찾고(세포마다 가장 잘 맞는 하나), 그 이동의 가운데 값으로 다듬는다.
        //    흐름 방향으로는 넉넉히 받아 위치에 따른 속도 차이를 본다.
        var moved = new List<double>(); var mdx = new List<double>(); var mdy = new List<double>();
        for (var pass = 0; pass < 3; pass++)
        {
            var len = Math.Sqrt(cx * cx + cy * cy);
            double ux = len > 1 ? cx / len : 1, uy = len > 1 ? cy / len : 0;
            var cross = pass == 0 ? Bin * 1.5 : CrossTolerance;
            var along = Math.Max(pass == 0 ? Bin * 1.5 : 12, len * AlongTolerance);
            moved.Clear(); mdx.Clear(); mdy.Clear();
            for (var i = 0; i < na; i++)
            {
                var bestErr = double.MaxValue; double bestAlong = 0, bestDx = 0, bestDy = 0;
                for (var j = 0; j < nb; j++)
                {
                    double dx = bx[j] - ax[i], dy = by[j] - ay[i];
                    double a = (dx - cx) * ux + (dy - cy) * uy, c = -(dx - cx) * uy + (dy - cy) * ux;
                    if (Math.Abs(c) > cross || Math.Abs(a) > along) continue;
                    var err = Math.Abs(a) / along + Math.Abs(c) / cross;
                    if (err < bestErr) { bestErr = err; bestAlong = dx * ux + dy * uy; bestDx = dx; bestDy = dy; }
                }
                if (bestErr < double.MaxValue) { moved.Add(bestAlong); mdx.Add(bestDx); mdy.Add(bestDy); }
            }
            if (moved.Count < MinMatches) return null;
            mdx.Sort(); mdy.Sort();
            cx = mdx[mdx.Count / 2]; cy = mdy[mdy.Count / 2];
        }
        if (moved.Count * 10 < Math.Min(na, nb)) return null;
        moved.Sort();
        return new Shift(cx, cy, moved.Count, moved[(int)(moved.Count * 0.1)], moved[Math.Min(moved.Count - 1, (int)(moved.Count * 0.9))]);
    }

    /// <summary>한 번의 연속 촬영에서 잰 유속. ShiftFraction: 한 프레임 동안 화면(채널 방향 길이)의 몇 배를 흘렀는가(1 = 겹침도 빈틈도 없음).</summary>
    public sealed record Summary(int Pairs, int Measured, double ShiftPx, double ShiftFraction, double SpeedPxPerMs, double RecommendedMs, double SpreadPercent)
    {
        /// <summary>겹침이 적어 맞춘 세포가 적거나, 못 잰 프레임이 많다.</summary>
        public bool Shaky => ShiftFraction > 0.7 || Measured * 2 < Pairs;
    }

    /// <summary>연속 촬영의 프레임을 찍은 순서대로 넣으면 프레임 사이 이동을 재서 모은다.</summary>
    public sealed class Tracker
    {
        private IReadOnlyList<Detection>? _last;
        private double _lastMs;
        private int _pairs;
        private readonly List<(double Px, double Ms, double Field, double Low, double High)> _shifts = [];

        /// <summary>다음 프레임을 넣는다. 반환: 바로 앞 프레임에서 이 프레임까지 화면의 몇 배를 흘렀는가(못 재면 null).</summary>
        public double? Add(IReadOnlyList<Detection> detections, double capturedMs, PixelRect roi)
        {
            double? fraction = null;
            if (_last != null && capturedMs > _lastMs)
            {
                _pairs++;
                if (Between(_last, detections) is { } s)
                {
                    double field = s.Horizontal ? roi.Width : roi.Height;
                    if (field > 0) { _shifts.Add((s.Length, capturedMs - _lastMs, field, s.Low, s.High)); fraction = s.Length / field; }
                }
            }
            _last = detections; _lastMs = capturedMs;
            return fraction;
        }

        /// <summary>프레임이 빠졌다(건너뜀). 다음 프레임은 앞 프레임과 이어 재지 않는다.</summary>
        public void Break() => _last = null;

        public Summary? Summarize()
        {
            if (_shifts.Count == 0) return null;
            double px = _shifts.Sum(s => s.Px), ms = _shifts.Sum(s => s.Ms);
            var field = _shifts.Average(s => s.Field);
            var speed = px / ms;                                   // 프레임 간격의 흔들림은 합에서 상쇄된다
            var mean = px / _shifts.Count;
            var spread = mean > 1 ? _shifts.Average(s => (s.High - s.Low) / 2) / mean * 100 : 0;
            return new Summary(_pairs, _shifts.Count, mean, _shifts.Average(s => s.Px / s.Field), speed,
                speed > 1e-6 ? field / speed : double.PositiveInfinity, spread);
        }
    }
}
