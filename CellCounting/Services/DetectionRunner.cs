using System.Windows.Media.Imaging;
using CellCounting.Models;

namespace CellCounting.Services;

/// <summary>
/// 전처리 → 검출 → 크기 필터 → (선택) 생/사 재분류. 추론 탭과 라벨링 탭의 자동 라벨이 같은 과정을 쓰되,
/// 모델과 설정은 각자 자기 것을 넘긴다. UI 상태가 없으므로 백그라운드 스레드에서 호출할 수 있다.
/// </summary>
public static class DetectionRunner
{
    public sealed record Options
    {
        public float ConfThreshold { get; init; } = 0.25f;
        public float NmsIoU { get; init; } = 0.5f;
        /// <summary>포함 관계 중복 제거 임계값. 0 이면 끔.</summary>
        public float NmsContainment { get; init; } = 0.6f;
        public bool SizeFilter { get; init; } = true;
        /// <summary>크기 필터 기준 박스 크기(px). 0 이면 자동.</summary>
        public double SizeReferencePx { get; init; }
    }

    /// <summary>박스는 원본 프레임 좌표. Roi 는 실제로 검출한 영역, SpanPx 는 벽 간 거리(배율 자동 보정), FilterNote 는 크기 필터 요약.</summary>
    public sealed record Result(List<Detection> Detections, PixelRect Roi, int SpanPx, string FilterNote);

    public static Result Run(OnnxDetector detector, OnnxPatchClassifier? classifier, PreprocessPipeline preprocess,
        IReadOnlyList<LabelClass> classes, Options options, BitmapSource bitmap, PixelRect? storedRoi = null,
        string? sampleKey = null, IReadOnlyList<string>? sampleFrames = null)
        => Run(detector, classifier, preprocess, classes, options, ImageUtils.ToBgr24(bitmap), storedRoi, sampleKey, sampleFrames);

    /// <summary>이미 메모리에 있는 BGR24 프레임을 바로 검출한다(카메라 프레임: 파일을 거치지 않는다).</summary>
    public static Result Run(OnnxDetector detector, OnnxPatchClassifier? classifier, PreprocessPipeline preprocess,
        IReadOnlyList<LabelClass> classes, Options options, ImageUtils.RgbBuffer frame, PixelRect? storedRoi = null,
        string? sampleKey = null, IReadOnlyList<string>? sampleFrames = null)
    {
        detector.ConfThreshold = options.ConfThreshold; detector.NmsIoU = options.NmsIoU;
        detector.NmsContainment = options.NmsContainment;
        detector.ContainmentGroup = DetectionFilters.ContainmentGroups(classes);
        detector.ClassRemap = OnnxDetector.BuildClassRemap(detector.ClassNames, classes);
        var pre = preprocess.Run(frame, storedRoi, sampleKey, sampleFrames);
        var dets = detector.Detect(pre.Image);
        var note = "";
        if (options.SizeFilter)
        {
            var f = DetectionFilters.BySize(dets, classes, options.SizeReferencePx);
            dets = f.Kept;
            note = f.ReferencePx <= 0 ? "크기 필터: 세포 검출이 적어 적용 안 함"
                : $"크기 필터: 기준 {f.ReferencePx:F0}px ({(f.Auto ? "자동" : "수동")}), {f.Removed}개 제거";
        }
        if (classifier != null) dets = classifier.Reclassify(pre.Image, dets);
        return new Result(PreprocessPipeline.FromRoi(dets, pre.Roi), pre.Roi, pre.ChannelSpanPx, note);
    }
}
