using CellCounting.Models;

namespace CellCounting.Services;

/// <summary>
/// 프레임별 검출 결과 → 카운트/생존율/농도.
/// 정지 프레임(StopFlow) 가정: 프레임마다 독립 카운트, 농도는 프레임 평균.
/// 연속 영상(Continuous) 모드는 추적기(ByteTrack 등)로 ID 를 부여한 뒤 고유 ID 수를 세야 한다. (TODO)
/// </summary>
public static class CountingService
{
    public static CountResult Count(IReadOnlyList<Detection> dets, IReadOnlyList<LabelClass> classes, CaptureSettings cap, int frameWidthPx, int frameHeightPx)
    {
        var role = classes.ToDictionary(c => c.Id, c => c.Role);
        int live = 0, dead = 0, other = 0;
        foreach (var d in dets)
        {
            switch (role.GetValueOrDefault(d.ClassId, ViabilityRole.None))
            {
                case ViabilityRole.Live: live++; break;
                case ViabilityRole.Dead: dead++; break;
                default: other++; break;
            }
        }
        var volUl = FrameVolumeMicroliters(cap, frameWidthPx, frameHeightPx);
        var conc = volUl > 0 ? (live + dead) / volUl * 1000.0 * cap.DilutionFactor : double.NaN;
        return new CountResult { Live = live, Dead = dead, Other = other, ConcentrationPerMl = conc };
    }

    /// <summary>프레임 부피(µL) = 가로(µm) × 세로(µm) × 챔버 깊이(µm) × 1e-9.</summary>
    public static double FrameVolumeMicroliters(CaptureSettings cap, int w, int h)
    {
        var wUm = w * cap.MicronsPerPixel; var hUm = h * cap.MicronsPerPixel;
        return wUm * hUm * cap.ChamberDepthMicrons * 1e-9;
    }

    public static CountResult Aggregate(IReadOnlyList<CountResult> frames)
    {
        if (frames.Count == 0) return new CountResult();
        var concs = frames.Select(f => f.ConcentrationPerMl).Where(c => !double.IsNaN(c)).ToList();
        return new CountResult
        {
            Live = frames.Sum(f => f.Live), Dead = frames.Sum(f => f.Dead), Other = frames.Sum(f => f.Other),
            ConcentrationPerMl = concs.Count > 0 ? concs.Average() : double.NaN,
        };
    }
}
