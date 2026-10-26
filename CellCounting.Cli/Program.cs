// WPF 없이 같은 추론 코드(OnnxDetector / OnnxPatchClassifier / CountingService)를 실행하는 CLI.
// 용도: Python(infer_check.py)과의 패리티 검증, 배치 처리, CI.
//
//   CellCounting.Cli detect --model best.onnx --image frame.png [--classifier cls.onnx] [--conf 0.25] [--iou 0.5] [--cpu] [--no-tile]
//   CellCounting.Cli detect --model best.onnx --dir frames/ [--um-per-px 0.5 --depth-um 100 --dilution 2]
//
// 출력: JSON 한 덩어리 (detections, per_class, counts, provider, ms).
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using CellCounting.Models;
using CellCounting.Services;

var inv = CultureInfo.InvariantCulture;
if (args.Length == 0 || args[0] != "detect") { Console.Error.WriteLine("usage: CellCounting.Cli detect --model <onnx> (--image <png> | --dir <folder>) [options]"); return 2; }

string? Opt(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
bool Flag(string name) => Array.IndexOf(args, name) >= 0;

var model = Opt("--model") ?? throw new ArgumentException("--model 필요");
var image = Opt("--image"); var dir = Opt("--dir");
var conf = float.Parse(Opt("--conf") ?? "0.25", inv);
var iou = float.Parse(Opt("--iou") ?? "0.5", inv);
var cap = new CaptureSettings
{
    MicronsPerPixel = double.Parse(Opt("--um-per-px") ?? "0.5", inv),
    ChamberDepthMicrons = double.Parse(Opt("--depth-um") ?? "100", inv),
    DilutionFactor = double.Parse(Opt("--dilution") ?? "1", inv),
};
var classes = LabelClass.DefaultTrypanBlue();

using var det = new OnnxDetector(model, preferGpu: !Flag("--cpu")) { ConfThreshold = conf, NmsIoU = iou, DisableTiling = Flag("--no-tile") };
using var cls = Opt("--classifier") is { } cp ? new OnnxPatchClassifier(cp) : null;

var files = image != null ? [image]
    : Directory.EnumerateFiles(dir ?? throw new ArgumentException("--image 또는 --dir 필요"))
        .Where(f => new[] { ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff" }.Contains(Path.GetExtension(f).ToLowerInvariant()))
        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();

var frames = new List<object>(); var results = new List<CountResult>();
foreach (var f in files)
{
    var bmp = ImageUtils.LoadBitmap(f);
    var buf = ImageUtils.ToBgr24(bmp);
    var sw = Stopwatch.StartNew();
    var dets = det.Detect(buf);
    if (cls != null) dets = cls.Reclassify(buf, dets);
    sw.Stop();
    var r = CountingService.Count(dets, classes, cap, buf.Width, buf.Height);
    results.Add(r);
    frames.Add(new
    {
        file = Path.GetFileName(f), width = buf.Width, height = buf.Height, ms = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
        detections = dets.Count,
        per_class = dets.GroupBy(d => d.ClassId).OrderBy(g => g.Key).ToDictionary(g => g.Key.ToString(), g => g.Count()),
        live = r.Live, dead = r.Dead, other = r.Other, viability = Math.Round(r.Viability, 4), concentration_per_ml = r.ConcentrationPerMl,
        boxes = image != null ? dets.Take(50).Select(d => new[] { d.X1, d.Y1, d.X2, d.Y2, d.Score, d.ClassId }).ToList() : null,
    });
}
var agg = CountingService.Aggregate(results);
var output = new
{
    model = Path.GetFileName(model), provider = det.Provider, input_size = det.InputSize, tiling = !det.DisableTiling,
    frames,
    total = new { live = agg.Live, dead = agg.Dead, other = agg.Other, viability = Math.Round(agg.Viability, 4), concentration_per_ml = agg.ConcentrationPerMl },
};
Console.WriteLine(JsonSerializer.Serialize(output, new JsonSerializerOptions { WriteIndented = true }));
return 0;
