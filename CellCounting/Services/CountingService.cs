using CellCounting.Models;

namespace CellCounting.Services;

/// <summary>
/// 프레임별 검출 결과 → 카운트/생존율/농도.
/// 정지 프레임(StopFlow) 가정: 프레임마다 독립 카운트, 농도는 프레임 평균.
/// 프레임 면적은 실제로 검출한 영역(ROI)이어야 하고, 배율은 채널 높이가 설정되어 있으면 벽 간 거리로 자동 보정한다.
/// </summary>
public static class CountingService
{
    /// <summary>
    /// 유효 배율(µm/px). 채널 설계 높이가 설정되어 있고 벽 간 거리(px)를 알면 그 비로, 아니면 수동 값.
    /// </summary>
    public static double EffectiveMicronsPerPixel(CaptureSettings cap, int channelSpanPx = 0)
        => cap.ChannelHeightMicrons > 0 && channelSpanPx > 0 ? cap.ChannelHeightMicrons / channelSpanPx : cap.MicronsPerPixel;

    public static bool IsAutoCalibrated(CaptureSettings cap, int channelSpanPx) => cap.ChannelHeightMicrons > 0 && channelSpanPx > 0;

    public static CountResult Count(IReadOnlyList<Detection> dets, IReadOnlyList<LabelClass> classes, CaptureSettings cap,
        int frameWidthPx, int frameHeightPx, int channelSpanPx = 0)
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
        var volUl = FrameVolumeMicroliters(cap, frameWidthPx, frameHeightPx, channelSpanPx);
        var conc = volUl > 0 ? (live + dead) / volUl * 1000.0 * cap.DilutionFactor : double.NaN;
        return new CountResult { Live = live, Dead = dead, Other = other, ConcentrationPerMl = conc };
    }

    /// <summary>프레임 부피(µL) = 가로(µm) × 세로(µm) × 챔버 깊이(µm) × 1e-9.</summary>
    public static double FrameVolumeMicroliters(CaptureSettings cap, int w, int h, int channelSpanPx = 0)
    {
        var umPerPx = EffectiveMicronsPerPixel(cap, channelSpanPx);
        var wUm = w * umPerPx; var hUm = h * umPerPx;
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
