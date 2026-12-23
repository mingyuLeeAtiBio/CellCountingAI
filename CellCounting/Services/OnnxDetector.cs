using System.IO;
using System.Windows.Media.Imaging;
using CellCounting.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace CellCounting.Services;

/// <summary>
/// YOLO 계열 ONNX 검출기. 다음 출력 형식을 자동 인식한다.
///   [1, 4+nc, N]  : YOLOv8/11 표준 export (NMS 필요)
///   [1, N, 4+nc]  : 전치된 변형
///   [1, N, 6]     : end-to-end export (YOLO26, 또는 nms=True) → x1,y1,x2,y2,conf,cls
/// 세포는 작으므로 큰 프레임은 타일로 잘라 추론한 뒤 전역 NMS 로 병합한다.
/// </summary>
public sealed class OnnxDetector : IDisposable
{
    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly int _inputSize;

    public string ModelPath { get; }
    public string Provider { get; }
    public int InputSize => _inputSize;

    public float ConfThreshold { get; set; } = 0.25f;
    public float NmsIoU { get; set; } = 0.5f;
    /// <summary>
    /// 포함 관계 중복 제거 임계값. 두 박스가 겹친 면적이 작은 박스 면적의 이 비율을 넘으면 점수 낮은 쪽을 지운다.
    /// 한 세포에 꽉 끼는 박스와 넉넉한 박스가 함께 나오거나(IoU 는 낮음), 타일 경계에서 잘린 박스가 온전한 박스 안에 들어가는 경우를 잡는다.
    /// 0 이하이면 끈다.
    /// </summary>
    public float NmsContainment { get; set; } = 0.6f;
    /// <summary>포함 관계 판정을 적용할 최대 면적비(큰 박스/작은 박스). 이보다 크게 차이 나면 중복이 아니라 다른 물체로 본다.</summary>
    public float ContainmentMaxAreaRatio { get; set; } = 6f;
    /// <summary>클래스 Id → 포함 관계 그룹. 같은 그룹끼리만 포함 관계로 지운다(예: live/dead 는 한 그룹, cluster 는 별도). null 이면 모두 같은 그룹.</summary>
    public Func<int, int>? ContainmentGroup { get; set; }
    /// <summary>타일 겹침 비율. 0.2 = 20%.</summary>
    public float TileOverlap { get; set; } = 0.2f;
    /// <summary>Ultralytics 가 ONNX 메타데이터("names")에 넣어 둔 모델 클래스 이름(모델 번호 순). 없으면 null.</summary>
    public IReadOnlyList<string>? ClassNames { get; }
    /// <summary>
    /// 모델 클래스 번호 → 프로젝트 클래스 Id. -1 이면 그 검출을 버린다. null 이면 번호를 그대로 쓴다.
    /// 내보내기는 라벨이 있는 클래스만 0 부터 다시 번호를 매기므로, 측정할 때 이름으로 되돌려야 한다(<see cref="BuildClassRemap"/>).
    /// </summary>
    public int[]? ClassRemap { get; set; }
    /// <summary>true 면 입력이 InputSize 보다 커도 타일링하지 않고 전체를 축소한다.</summary>
    public bool DisableTiling { get; set; }

    public OnnxDetector(string modelPath, bool preferGpu = true)
    {
        ModelPath = modelPath;
        (_session, Provider) = CreateSession(modelPath, preferGpu);
        _inputName = _session.InputMetadata.Keys.First();
        var dims = _session.InputMetadata[_inputName].Dimensions;
        SupportsBatch = dims.Length == 4 && dims[0] <= 0;
        _inputSize = dims.Length == 4 && dims[2] > 0 ? dims[2] : MetadataImageSize(_session) ?? 640;
        try { ClassNames = _session.ModelMetadata.CustomMetadataMap.TryGetValue("names", out var n) ? ParseNames(n) : null; }
        catch { ClassNames = null; }
    }

    /// <summary>Ultralytics 메타데이터의 파이썬 dict 표기("{0: 'live', 1: 'dead'}")를 번호 순 이름 목록으로 읽는다.</summary>
    public static IReadOnlyList<string>? ParseNames(string meta)
    {
        var ms = System.Text.RegularExpressions.Regex.Matches(meta, @"(\d+)\s*:\s*(?:'((?:[^'\\]|\\.)*)'|""((?:[^""\\]|\\.)*)"")");
        if (ms.Count == 0) return null;
        var map = new SortedDictionary<int, string>();
        foreach (System.Text.RegularExpressions.Match m in ms)
            map[int.Parse(m.Groups[1].Value)] = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
        var list = new string[map.Keys.Max() + 1];
        for (var i = 0; i < list.Length; i++) list[i] = map.TryGetValue(i, out var s) ? s : "";
        return list;
    }

    /// <summary>
    /// 모델 클래스 이름을 프로젝트 클래스에 이름으로(대소문자 무시) 맞춘다. 이름이 없는 모델은 null(번호 그대로).
    /// 이름이 프로젝트에 없으면 같은 번호의 프로젝트 클래스가 다른 모델 클래스에 쓰이지 않았을 때만 그 번호를 쓰고, 아니면 버린다(-1).
    /// </summary>
    public static int[]? BuildClassRemap(IReadOnlyList<string>? modelNames, IEnumerable<LabelClass> classes)
    {
        if (modelNames is null || modelNames.Count == 0) return null;
        var list = classes.ToList();
        var map = new int[modelNames.Count];
        var taken = new HashSet<int>();
        for (var i = 0; i < map.Length; i++)
        {
            var c = list.FirstOrDefault(c => string.Equals(c.Name, modelNames[i], StringComparison.OrdinalIgnoreCase));
            map[i] = c?.Id ?? int.MinValue;
            if (c != null) taken.Add(c.Id);
        }
        for (var i = 0; i < map.Length; i++)
            if (map[i] == int.MinValue)
                map[i] = list.Any(c => c.Id == i) && !taken.Contains(i) ? i : -1;
        return map;
    }

    /// <summary>동적 크기로 내보낸 모델은 입력 차원이 -1 이므로 Ultralytics 가 넣어 둔 메타데이터 imgsz("[640, 640]")에서 읽는다.</summary>
    private static int? MetadataImageSize(InferenceSession session)
    {
        try
        {
            if (!session.ModelMetadata.CustomMetadataMap.TryGetValue("imgsz", out var v)) return null;
            var m = System.Text.RegularExpressions.Regex.Match(v, @"\d+");
            return m.Success && int.TryParse(m.Value, out var n) && n > 0 ? n : null;
        }
        catch { return null; }
    }

    private static (InferenceSession, string) CreateSession(string path, bool preferGpu)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("ONNX 모델이 없습니다.", path);
        if (preferGpu)
        {
            // 전용 메모리가 가장 큰 장치(보통 외장 GPU)를 먼저 쓰고, 안 되면 0번 장치, 그것도 안 되면 CPU.
            var best = GpuAdapters.PickFastest(GpuAdapters.List());
            var tries = new List<(int id, string name)>();
            if (best != null) tries.Add((best.Index, $"DirectML · {best.Name}"));
            if (best is not { Index: 0 }) tries.Add((0, "DirectML"));
            foreach (var (id, name) in tries)
            {
                try
                {
                    var o = new SessionOptions { ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, EnableMemoryPattern = false };
                    o.AppendExecutionProvider_DML(id);
                    return (new InferenceSession(path, o), name);
                }
                catch (Exception) { /* 이 장치 실패 → 다음 후보 */ }
            }
        }
        return (new InferenceSession(path, new SessionOptions()), "CPU");
    }

    public List<Detection> Detect(BitmapSource image) => Detect(ImageUtils.ToBgr24(image));

    /// <summary>마지막 Detect 호출의 단계별 시간(ms)과 타일 수. 성능 점검용.</summary>
    public readonly record struct Timings(double PrepareMs, double RunMs, double ParseMs, int Tiles, int Batches);
    public Timings LastTimings { get; private set; }

    /// <summary>모델이 배치 차원을 가변으로 받는지(동적 배치로 내보낸 모델). true 면 타일을 묶어 한 번에 실행한다.</summary>
    public bool SupportsBatch { get; }
    /// <summary>한 번에 묶어 실행할 최대 타일 수.</summary>
    public int MaxBatch { get; set; } = 16;

    public List<Detection> Detect(ImageUtils.RgbBuffer img)
    {
        var s = _inputSize; var plane = 3 * s * s;
        var tiles = Tiles(img.Width, img.Height).ToList();
        var n = tiles.Count;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // 1) 타일 → 텐서: 타일마다 독립이라 병렬로 채운다(이전에는 타일 하나씩 순차 처리).
        var data = new float[n * plane];
        var geom = new (double scale, int padX, int padY)[n];
        Parallel.For(0, n, i =>
        {
            var (tx, ty, tw, th) = tiles[i];
            // 레터박스: 비율 유지 축소 후 중앙 배치
            var scale = Math.Min((double)s / tw, (double)s / th);
            var rw = Math.Max(1, (int)Math.Round(tw * scale)); var rh = Math.Max(1, (int)Math.Round(th * scale));
            var padX = (s - rw) / 2; var padY = (s - rh) / 2;
            geom[i] = (scale, padX, padY);
            ImageUtils.ResizeRegionToTensor(img, tx, ty, tw, th, data.AsSpan(i * plane, plane), s, s, padX, padY, rw, rh);
        });
        var prepMs = sw.Elapsed.TotalMilliseconds; sw.Restart();

        // 2) 실행: 동적 배치 모델이면 MaxBatch 개씩 묶어서, 아니면 한 장씩.
        var perTile = new List<Detection>[n];
        double runMs = 0, parseMs = 0; var batches = 0;
        var step = SupportsBatch ? Math.Max(1, MaxBatch) : 1;
        for (var start = 0; start < n; start += step)
        {
            var count = Math.Min(step, n - start);
            var tensor = new DenseTensor<float>(data.AsMemory(start * plane, count * plane), [count, 3, s, s]);
            sw.Restart();
            using var results = _session.Run([NamedOnnxValue.CreateFromTensor(_inputName, tensor)]);
            runMs += sw.Elapsed.TotalMilliseconds; sw.Restart();
            batches++;

            var output = results.First().AsTensor<float>();
            var dims = output.Dimensions.ToArray();
            var flat = output is DenseTensor<float> dt ? dt.Buffer : output.ToArray().AsMemory();
            var s0 = start;
            var remap = ClassRemap;
            Parallel.For(0, count, k =>
            {
                var i = s0 + k;
                var (tx, ty, _, _) = tiles[i]; var (scale, padX, padY) = geom[i];
                var raw = ParseOutput(flat.Span, dims, k);
                var dets = new List<Detection>(raw.Count);
                foreach (var d in raw)
                {
                    var cls = d.ClassId;
                    if (remap != null) { cls = cls >= 0 && cls < remap.Length ? remap[cls] : -1; if (cls < 0) continue; }
                    // 레터박스 → 타일 → 전체 이미지 좌표
                    var x1 = (float)((d.X1 - padX) / scale) + tx; var y1 = (float)((d.Y1 - padY) / scale) + ty;
                    var x2 = (float)((d.X2 - padX) / scale) + tx; var y2 = (float)((d.Y2 - padY) / scale) + ty;
                    x1 = Math.Clamp(x1, 0, img.Width); x2 = Math.Clamp(x2, 0, img.Width);
                    y1 = Math.Clamp(y1, 0, img.Height); y2 = Math.Clamp(y2, 0, img.Height);
                    if (x2 - x1 < 1 || y2 - y1 < 1) continue;
                    dets.Add(new Detection(x1, y1, x2, y2, cls, d.Score));
                }
                perTile[i] = dets;
            });
            parseMs += sw.Elapsed.TotalMilliseconds;
        }

        var all = new List<Detection>();
        foreach (var l in perTile) all.AddRange(l);   // 타일 순서대로 합쳐 결과가 실행 방식과 무관하게 같도록 한다
        LastTimings = new Timings(prepMs, runMs, parseMs, n, batches);
        return Nms(all, NmsIoU, NmsContainment, ContainmentMaxAreaRatio, ContainmentGroup);
    }

    /// <summary>학습 내보내기(<see cref="Tiling"/>)와 같은 격자: 마지막 타일을 끝에 정렬해 모든 타일이 입력 크기와 같다.</summary>
    private IEnumerable<(int x, int y, int w, int h)> Tiles(int w, int h)
    {
        var s = _inputSize;
        if (DisableTiling || (w <= s && h <= s)) { yield return (0, 0, w, h); yield break; }
        foreach (var t in Tiling.Grid(w, h, s, TileOverlap)) yield return (t.X, t.Y, t.Width, t.Height);
    }

    /// <summary>
    /// 출력 버퍼에서 배치 b 번째 이미지의 후보 박스를 읽는다(입력 텐서 좌표계). 타일 단위 NMS 까지 수행.
    /// 텐서 인덱서 대신 평탄한 버퍼를 직접 읽는다(인덱서는 원소마다 다차원 계산을 해서 느리다).
    /// </summary>
    private List<Detection> ParseOutput(ReadOnlySpan<float> t, int[] dims, int b)
    {
        var list = new List<Detection>();
        if (dims.Length != 3) return list;
        int d1 = dims[1], d2 = dims[2];
        var baseOff = b * d1 * d2;

        if (d2 == 6 && d1 != 6)
        {
            // [B, N, 6] end-to-end
            for (var i = 0; i < d1; i++)
            {
                var o = baseOff + i * 6;
                var conf = t[o + 4];
                if (conf < ConfThreshold) continue;
                list.Add(new Detection(t[o], t[o + 1], t[o + 2], t[o + 3], (int)t[o + 5], conf));
            }
            return list;
        }

        // 채널 우선 [B, 4+nc, N] 인지 앵커 우선 [B, N, 4+nc] 인지 판별: 보통 N(8400) >> 4+nc
        var channelFirst = d1 < d2;
        var nAnchors = channelFirst ? d2 : d1;
        var nCh = channelFirst ? d1 : d2;
        var nc = nCh - 4;
        if (nc <= 0) return list;

        for (var i = 0; i < nAnchors; i++)
        {
            var best = -1; var bestScore = ConfThreshold;
            for (var c = 0; c < nc; c++)
            {
                var sc = channelFirst ? t[baseOff + (4 + c) * nAnchors + i] : t[baseOff + i * nCh + 4 + c];
                if (sc > bestScore) { bestScore = sc; best = c; }
            }
            if (best < 0) continue;
            float cx, cy, w, h;
            if (channelFirst) { cx = t[baseOff + i]; cy = t[baseOff + nAnchors + i]; w = t[baseOff + 2 * nAnchors + i]; h = t[baseOff + 3 * nAnchors + i]; }
            else { var o = baseOff + i * nCh; cx = t[o]; cy = t[o + 1]; w = t[o + 2]; h = t[o + 3]; }
            list.Add(new Detection(cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2, best, bestScore));
        }
        return Nms(list, NmsIoU);
    }

    /// <summary>
    /// 클래스 무관(agnostic) NMS. 같은 세포에 live/dead 박스가 겹치면 점수 높은 쪽만 남긴다.
    /// containThr > 0 이면 IoU 가 낮아도 한 박스가 다른 박스에 대부분 포함될 때(겹침 / 작은 박스 면적 > containThr) 중복으로 본다.
    /// 단, 면적비가 maxAreaRatio 를 넘거나 group 이 다르면 포함 관계로는 지우지 않는다(큰 응집체 박스가 안의 세포를 지우지 않도록).
    /// </summary>
    public static List<Detection> Nms(List<Detection> dets, float iouThr, float containThr = 0f, float maxAreaRatio = 6f, Func<int, int>? group = null)
    {
        var sorted = dets.OrderByDescending(d => d.Score).ToList();
        var keep = new List<Detection>();
        var removed = new bool[sorted.Count];
        for (var i = 0; i < sorted.Count; i++)
        {
            if (removed[i]) continue;
            var a = sorted[i];
            keep.Add(a);
            for (var j = i + 1; j < sorted.Count; j++)
            {
                if (removed[j]) continue;
                var b = sorted[j];
                if (a.IoU(b) > iouThr) { removed[j] = true; continue; }
                if (containThr <= 0) continue;
                if (group != null && group(a.ClassId) != group(b.ClassId)) continue;
                float small = Math.Min(a.Area, b.Area), large = Math.Max(a.Area, b.Area);
                if (small <= 0 || large > maxAreaRatio * small) continue;
                if (Intersection(a, b) > containThr * small) removed[j] = true;
            }
        }
        return keep;
    }

    private static float Intersection(in Detection a, in Detection b)
    {
        var ix = Math.Max(0, Math.Min(a.X2, b.X2) - Math.Max(a.X1, b.X1));
        var iy = Math.Max(0, Math.Min(a.Y2, b.Y2) - Math.Max(a.Y1, b.Y1));
        return ix * iy;
    }

    public void Dispose() => _session.Dispose();
}
