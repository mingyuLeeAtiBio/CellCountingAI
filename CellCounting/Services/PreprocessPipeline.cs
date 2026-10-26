using CellCounting.Models;
using static CellCounting.Services.ImageUtils;

namespace CellCounting.Services;

/// <summary>
/// 설정에 따라 ROI 크롭 + 배경 보정을 적용한다. 라벨링 표시·YOLO 내보내기·추론이 같은 인스턴스를 공유해
/// 학습 이미지와 추론 이미지의 전처리가 항상 일치한다. 샘플별 중앙값 배경은 캐시된다.
/// </summary>
public sealed class PreprocessPipeline
{
    private readonly Dictionary<string, RgbBuffer> _medianCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    public PreprocessSettings Settings { get; set; }

    public PreprocessPipeline(PreprocessSettings settings) { Settings = settings; }

    /// <summary><see cref="ChannelSpanPx"/> 는 검출된 벽 안쪽 거리(px). 0 이면 벽을 못 찾았거나 자동 ROI 가 꺼진 것으로, 배율 자동 보정을 쓸 수 없다.</summary>
    public sealed record Result(RgbBuffer Image, PixelRect Roi, bool BackgroundCorrected, int ChannelSpanPx = 0);

    public void ClearCache() { lock (_lock) _medianCache.Clear(); }

    /// <summary>전처리가 꺼져 있거나 자동 ROI 가 꺼져 있으면 전체 영역. 아니면 벽을 검출한다.</summary>
    public PixelRect ResolveRoi(RgbBuffer raw, PixelRect? stored) => ResolveChannel(raw, stored).Roi;

    /// <summary>
    /// ROI 와 채널 폭(px)을 함께 돌려준다. 저장된 ROI 가 있으면 크롭에는 그것을 쓰되,
    /// 채널 폭은 배율 보정을 위해 항상 현재 프레임에서 다시 측정한다(프로파일 계산은 수 ms).
    /// </summary>
    public (PixelRect Roi, int SpanPx) ResolveChannel(RgbBuffer raw, PixelRect? stored)
    {
        if (!Settings.Enabled || !Settings.AutoRoi) return (PixelRect.Full(raw.Width, raw.Height), 0);
        var det = Preprocessor.DetectChannel(raw, Settings.RoiMarginPx);
        var span = det.Found ? det.SpanPx : 0;
        if (stored is { } r && !r.IsEmpty && r.Right <= raw.Width && r.Bottom <= raw.Height) return (r, span);
        return (det.Roi, span);
    }

    /// <summary>
    /// 전체 프레임 이미지를 전처리한다. <paramref name="sampleKey"/> 와 <paramref name="sampleFrames"/> 는
    /// SampleMedian 모드에서 배경 중앙값을 만들 프레임 경로다(null 이면 플랫필드로 대체).
    /// </summary>
    public Result Run(RgbBuffer raw, PixelRect? storedRoi, string? sampleKey = null, IReadOnlyList<string>? sampleFrames = null)
    {
        var (roi, span) = ResolveChannel(raw, storedRoi);
        if (!Settings.Enabled) return new Result(raw, roi, false, span);

        var cropped = Crop(raw, roi.X, roi.Y, roi.Width, roi.Height);
        switch (Settings.Background)
        {
            case BackgroundMode.FlatField:
                return new Result(Preprocessor.Correct(cropped, Preprocessor.EstimateBackgroundFlat(cropped, Settings.CellDiameterPx)), roi, true, span);
            case BackgroundMode.SampleMedian:
            {
                var bg = sampleKey != null && sampleFrames != null ? GetSampleBackground(sampleKey, sampleFrames, raw.Width, raw.Height) : null;
                if (bg is null)
                    return new Result(Preprocessor.Correct(cropped, Preprocessor.EstimateBackgroundFlat(cropped, Settings.CellDiameterPx)), roi, true, span);
                return new Result(Preprocessor.Correct(cropped, bg, roi.X, roi.Y), roi, true, span);
            }
            default:
                return new Result(cropped, roi, false, span);
        }
    }

    /// <summary>샘플 프레임의 중앙값 배경(전체 프레임 크기). 크기가 다른 프레임은 건너뛴다. 캐시됨.</summary>
    public RgbBuffer? GetSampleBackground(string sampleKey, IReadOnlyList<string> framePaths, int width, int height)
    {
        var key = $"{sampleKey}|{width}x{height}|{Settings.MedianFrames}|{Settings.CellDiameterPx}";
        lock (_lock) { if (_medianCache.TryGetValue(key, out var cached)) return cached; }

        var n = Math.Max(3, Settings.MedianFrames);
        var picked = PickEvenly(framePaths, n);
        var frames = new List<RgbBuffer>();
        foreach (var p in picked)
        {
            try
            {
                var b = ToBgr24(LoadBitmap(p));
                if (b.Width == width && b.Height == height) frames.Add(b);
            }
            catch { /* 깨진 프레임은 건너뜀 */ }
        }
        if (frames.Count < 3) return null;
        var bg = Preprocessor.EstimateBackgroundMedian(frames, Settings.CellDiameterPx);
        lock (_lock) _medianCache[key] = bg;
        return bg;
    }

    private static List<string> PickEvenly(IReadOnlyList<string> all, int n)
    {
        if (all.Count <= n) return all.ToList();
        var r = new List<string>(n);
        for (var i = 0; i < n; i++) r.Add(all[(int)((long)i * all.Count / n)]);
        return r;
    }

    /// <summary>원본 좌표 박스를 ROI 기준으로 옮기고 ROI 에 맞게 자른다. 남는 부분이 없으면 null.</summary>
    public static (double X, double Y, double W, double H)? ToRoi(double x, double y, double w, double h, PixelRect roi)
    {
        var x1 = Math.Max(x, roi.X); var y1 = Math.Max(y, roi.Y);
        var x2 = Math.Min(x + w, roi.Right); var y2 = Math.Min(y + h, roi.Bottom);
        if (x2 - x1 < 1 || y2 - y1 < 1) return null;
        return (x1 - roi.X, y1 - roi.Y, x2 - x1, y2 - y1);
    }

    /// <summary>ROI 좌표 검출 결과를 원본 좌표로 되돌린다.</summary>
    public static List<Detection> FromRoi(IEnumerable<Detection> dets, PixelRect roi)
        => dets.Select(d => new Detection(d.X1 + roi.X, d.Y1 + roi.Y, d.X2 + roi.X, d.Y2 + roi.Y, d.ClassId, d.Score)).ToList();
}
