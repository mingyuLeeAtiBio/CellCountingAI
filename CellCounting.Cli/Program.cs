// WPF 없이 같은 추론 코드(OnnxDetector / OnnxPatchClassifier / CountingService)를 실행하는 CLI.
// 용도: Python(infer_check.py)과의 패리티 검증, 배치 처리, CI.
//
//   CellCounting.Cli detect --model best.onnx --image frame.png [--classifier cls.onnx] [--conf 0.25] [--iou 0.5] [--cpu] [--no-tile] [--preprocess]
//   CellCounting.Cli detect --model best.onnx --dir frames/ [--um-per-px 0.5 --depth-um 100 --dilution 2]
//   CellCounting.Cli preprocess --image frame.png --out out.png [--margin 12] [--bg none|flat|median] [--dir frames/] [--diameter 20] [--k 4] [--contrast 2]
//       → 채널 ROI 크롭 + 배경 보정 결과에 후보 박스를 그려 PNG 로 저장(전처리 파라미터 점검용).
//   detect 에 --preprocess 를 주면 같은 ROI 크롭 + 플랫필드 보정을 거쳐 검출한다(기본은 원본 그대로, Python 패리티용).
//
// 출력: JSON 한 덩어리 (detections, per_class, counts, provider, ms).
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using CellCounting.Models;
using CellCounting.Services;

var inv = CultureInfo.InvariantCulture;
var jsonOpt = new JsonSerializerOptions { WriteIndented = true };

string? Opt(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
bool Flag(string name) => Array.IndexOf(args, name) >= 0;
static List<string> ListImages(string dir) => Directory.EnumerateFiles(dir)
    .Where(f => new[] { ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".webp" }.Contains(Path.GetExtension(f).ToLowerInvariant()))
    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();

if (args.Length > 0 && args[0] == "preprocess")
{
    var src = Opt("--image") ?? throw new ArgumentException("--image 필요");
    var outPath = Opt("--out") ?? Path.ChangeExtension(src, ".pre.png");
    var settings = new PreprocessSettings
    {
        RoiMarginPx = int.Parse(Opt("--margin") ?? "12", inv),
        Background = (Opt("--bg") ?? "flat") switch { "none" => BackgroundMode.None, "median" => BackgroundMode.SampleMedian, _ => BackgroundMode.FlatField },
        CellDiameterPx = int.Parse(Opt("--diameter") ?? "20", inv),
        CandidateSensitivity = double.Parse(Opt("--k") ?? "4", inv),
        CandidateMinSizePx = double.Parse(Opt("--min-size") ?? "0", inv),   // 후보 박스 긴 변의 최소/최대(px), 0 = 자동
        CandidateMaxSizePx = double.Parse(Opt("--max-size") ?? "0", inv),
        CandidatePaddingPx = int.Parse(Opt("--pad") ?? "1", inv),            // 세포 윤곽과 박스 사이 여백(px)
        ContrastGain = double.Parse(Opt("--contrast") ?? "1", inv),
        DeadBlueRatioDelta = double.Parse(Opt("--dead-blue") ?? "0.04", inv),
        DeadRedDrop = double.Parse(Opt("--dead-red") ?? "0.10", inv),
        // --dead-rule bright|blue|ring (기본 bright = 위상차), --bright-core <비율>
        DeadRule = (Opt("--dead-rule") ?? "bright") switch { "blue" => DeadRule.BlueRatio, "ring" => DeadRule.RingRecovery, _ => DeadRule.BrightCore },
        BrightCoreMin = double.Parse(Opt("--bright-core") ?? "0.06", inv),
    };
    if (Opt("--margin") is null) settings.RoiMarginPx = new PreprocessSettings().RoiMarginPx;
    var pipe = new PreprocessPipeline(settings);
    var raw = ImageUtils.ToBgr24(ImageUtils.LoadBitmap(src));
    var sw0 = Stopwatch.StartNew();
    var bgFrames = Opt("--dir") is { } fd ? ListImages(fd) : null;
    var pre = pipe.Run(raw, null, bgFrames != null ? "cli" : null, bgFrames);
    var preMs = sw0.Elapsed.TotalMilliseconds;
    var names = LabelClass.DefaultTrypanBlue();
    var cands = Preprocessor.FindCandidates(pre.Image, settings.CellDiameterPx, settings.CandidateSensitivity, out var candInfo,
        deadBlueRatioDelta: settings.DeadRule == DeadRule.BlueRatio ? settings.DeadBlueRatioDelta : 0, deadRedDrop: settings.DeadRedDrop,
        brightCoreMin: settings.DeadRule == DeadRule.BrightCore ? settings.BrightCoreMin : 0,
        minSizePx: settings.CandidateMinSizePx, maxSizePx: settings.CandidateMaxSizePx, paddingPx: settings.CandidatePaddingPx);
    sw0.Stop();
    var shown = Preprocessor.EnhanceContrast(pre.Image, settings.ContrastGain);
    ImageUtils.SavePng(Preprocessor.DrawBoxes(shown, cands, id =>
    {
        var hex = names.FirstOrDefault(c => c.Id == id)?.ColorHex ?? "#FFFFFF";
        return (Convert.ToByte(hex[1..3], 16), Convert.ToByte(hex[3..5], 16), Convert.ToByte(hex[5..7], 16));
    }), outPath);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        input = new { width = raw.Width, height = raw.Height },
        roi = new { x = pre.Roi.X, y = pre.Roi.Y, width = pre.Roi.Width, height = pre.Roi.Height },
        channel_span_px = pre.ChannelSpanPx, roi_margin_px = settings.RoiMarginPx,
        background = settings.Background.ToString(), background_corrected = pre.BackgroundCorrected,
        preprocess_ms = Math.Round(preMs, 1), total_ms = Math.Round(sw0.Elapsed.TotalMilliseconds, 1),
        candidates = cands.Count, cell_size_px = Math.Round(candInfo.CellSizePx, 1), auto_size = candInfo.AutoSize, split_blobs = candInfo.Split,
        per_class = cands.GroupBy(d => d.ClassId).OrderBy(g => g.Key).ToDictionary(g => names.First(c => c.Id == g.Key).Name, g => g.Count()),
        dead_rule = settings.DeadRule.ToString(),
        boxes = cands.Select(d => new[] { d.X1 + pre.Roi.X, d.Y1 + pre.Roi.Y, d.X2 + pre.Roi.X, d.Y2 + pre.Roi.Y, d.ClassId }).ToList(),
        output = Path.GetFullPath(outPath),
    }, jsonOpt));
    return 0;
}

if (args.Length == 0 || args[0] != "detect")
{
    Console.Error.WriteLine("usage: CellCounting.Cli detect --model <onnx> (--image <png> | --dir <folder>) [--preprocess] [options]");
    Console.Error.WriteLine("       CellCounting.Cli preprocess --image <png> [--out <png>] [--bg none|flat|median] [--dir <frames>]");
    return 2;
}

var model = Opt("--model") ?? throw new ArgumentException("--model 필요");
var image = Opt("--image"); var dir = Opt("--dir");
var conf = float.Parse(Opt("--conf") ?? "0.25", inv);
var iou = float.Parse(Opt("--iou") ?? "0.5", inv);
var cap = new CaptureSettings
{
    MicronsPerPixel = double.Parse(Opt("--um-per-px") ?? "0.5", inv),
    ChannelHeightMicrons = double.Parse(Opt("--channel-um") ?? "0", inv),   // >0 이면 벽 간 px 로 µm/px 자동 보정
    ChamberDepthMicrons = double.Parse(Opt("--depth-um") ?? "100", inv),
    DilutionFactor = double.Parse(Opt("--dilution") ?? "1", inv),
};
var classes = LabelClass.DefaultTrypanBlue();
var prePipe = new PreprocessPipeline(new PreprocessSettings { Enabled = Flag("--preprocess") });

using var det = new OnnxDetector(model, preferGpu: !Flag("--cpu")) { ConfThreshold = conf, NmsIoU = iou, DisableTiling = Flag("--no-tile") };
// 후처리: --contain <0~1> 포함 관계 중복 제거(기본 0.6, 0 = 끔), --size-filter <auto|px> 크기 필터(기준 = 세포 박스 중앙값 또는 지정 px)
det.NmsContainment = float.Parse(Opt("--contain") ?? "0.6", inv);
det.ContainmentGroup = DetectionFilters.ContainmentGroups(classes);
var sizeRef = Opt("--size-filter") is { } sf ? (sf == "auto" ? 0.0 : double.Parse(sf, inv)) : (double?)null;
using var cls = Opt("--classifier") is { } cp ? new OnnxPatchClassifier(cp) : null;

var files = image != null ? [image] : ListImages(dir ?? throw new ArgumentException("--image 또는 --dir 필요"));

var frames = new List<object>(); var results = new List<CountResult>();
foreach (var f in files)
{
    var bmp = ImageUtils.LoadBitmap(f);
    var raw = ImageUtils.ToBgr24(bmp);
    var sw = Stopwatch.StartNew();
    var pre = prePipe.Run(raw, null);
    var preMsFrame = sw.Elapsed.TotalMilliseconds;
    var buf = pre.Image;
    var dets = det.Detect(buf);
    DetectionFilters.SizeFilterResult? sizeRes = null;
    if (sizeRef is { } sr) { sizeRes = DetectionFilters.BySize(dets, classes, sr); dets = sizeRes.Kept; }
    if (cls != null) dets = cls.Reclassify(buf, dets);
    dets = PreprocessPipeline.FromRoi(dets, pre.Roi);
    sw.Stop();
    var r = CountingService.Count(dets, classes, cap, buf.Width, buf.Height, pre.ChannelSpanPx);
    results.Add(r);
    frames.Add(new
    {
        file = Path.GetFileName(f), width = raw.Width, height = raw.Height,
        roi = new[] { pre.Roi.X, pre.Roi.Y, pre.Roi.Width, pre.Roi.Height },
        channel_span_px = pre.ChannelSpanPx,
        um_per_px = Math.Round(CountingService.EffectiveMicronsPerPixel(cap, pre.ChannelSpanPx), 5),
        auto_calibrated = CountingService.IsAutoCalibrated(cap, pre.ChannelSpanPx),
        ms = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
        timing = new { preprocess = Math.Round(preMsFrame, 1), tile_prepare = Math.Round(det.LastTimings.PrepareMs, 1), model_run = Math.Round(det.LastTimings.RunMs, 1),
                       parse = Math.Round(det.LastTimings.ParseMs, 1), tiles = det.LastTimings.Tiles, batches = det.LastTimings.Batches },
        detections = dets.Count,
        size_filter = sizeRes is null ? null : new { reference_px = Math.Round(sizeRes.ReferencePx, 1), removed = sizeRes.Removed, auto = sizeRes.Auto },
        per_class = dets.GroupBy(d => d.ClassId).OrderBy(g => g.Key).ToDictionary(g => g.Key.ToString(), g => g.Count()),
        live = r.Live, dead = r.Dead, other = r.Other, viability = Math.Round(r.Viability, 4), concentration_per_ml = r.ConcentrationPerMl,
        boxes = image != null ? dets.Take(500).Select(d => new[] { d.X1, d.Y1, d.X2, d.Y2, d.Score, d.ClassId }).ToList() : null,
    });
}
var agg = CountingService.Aggregate(results);
var output = new
{
    model = Path.GetFileName(model), provider = det.Provider, input_size = det.InputSize, tiling = !det.DisableTiling,
    preprocess = prePipe.Settings.Enabled, batch = det.SupportsBatch,
    frames,
    total = new { live = agg.Live, dead = agg.Dead, other = agg.Other, viability = Math.Round(agg.Viability, 4), concentration_per_ml = agg.ConcentrationPerMl },
};
Console.WriteLine(JsonSerializer.Serialize(output, jsonOpt));
return 0;
