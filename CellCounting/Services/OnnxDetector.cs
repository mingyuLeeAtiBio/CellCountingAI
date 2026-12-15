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
    /// <summary>true 면 입력이 InputSize 보다 커도 타일링하지 않고 전체를 축소한다.</summary>
    public bool DisableTiling { get; set; }

    public OnnxDetector(string modelPath, bool preferGpu = true)
    {
        ModelPath = modelPath;
        (_session, Provider) = CreateSession(modelPath, preferGpu);
        _inputName = _session.InputMetadata.Keys.First();
        var dims = _session.InputMetadata[_inputName].Dimensions;
        _inputSize = dims.Length == 4 && dims[2] > 0 ? dims[2] : 640;
    }

    private static (InferenceSession, string) CreateSession(string path, bool preferGpu)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("ONNX 모델이 없습니다.", path);
        if (preferGpu)
        {
            try
            {
                var o = new SessionOptions { ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, EnableMemoryPattern = false };
                o.AppendExecutionProvider_DML(0);
                return (new InferenceSession(path, o), "DirectML");
            }
            catch (Exception) { /* GPU 실패 → CPU */ }
        }
        return (new InferenceSession(path, new SessionOptions()), "CPU");
    }

    public List<Detection> Detect(BitmapSource image) => Detect(ImageUtils.ToBgr24(image));

    public List<Detection> Detect(ImageUtils.RgbBuffer img)
    {
        var all = new List<Detection>();
        foreach (var (tx, ty, tw, th) in Tiles(img.Width, img.Height))
            all.AddRange(RunTile(img, tx, ty, tw, th));
        return Nms(all, NmsIoU, NmsContainment, ContainmentMaxAreaRatio, ContainmentGroup);
    }

    /// <summary>학습 내보내기(<see cref="Tiling"/>)와 같은 격자: 마지막 타일을 끝에 정렬해 모든 타일이 입력 크기와 같다.</summary>
    private IEnumerable<(int x, int y, int w, int h)> Tiles(int w, int h)
    {
        var s = _inputSize;
        if (DisableTiling || (w <= s && h <= s)) { yield return (0, 0, w, h); yield break; }
        foreach (var t in Tiling.Grid(w, h, s, TileOverlap)) yield return (t.X, t.Y, t.Width, t.Height);
    }

    private List<Detection> RunTile(ImageUtils.RgbBuffer img, int tx, int ty, int tw, int th)
    {
        var s = _inputSize;
        // 레터박스: 비율 유지 축소 후 중앙 배치
        var scale = Math.Min((double)s / tw, (double)s / th);
        var rw = Math.Max(1, (int)Math.Round(tw * scale)); var rh = Math.Max(1, (int)Math.Round(th * scale));
        var padX = (s - rw) / 2; var padY = (s - rh) / 2;

        var data = new float[3 * s * s];
        ImageUtils.ResizeRegionToTensor(img, tx, ty, tw, th, data, s, s, padX, padY, rw, rh);
        var tensor = new DenseTensor<float>(data, [1, 3, s, s]);

        using var results = _session.Run([NamedOnnxValue.CreateFromTensor(_inputName, tensor)]);
        var output = results.First().AsTensor<float>();
        var raw = ParseOutput(output);

        var dets = new List<Detection>(raw.Count);
        foreach (var d in raw)
        {
            // 레터박스 → 타일 → 전체 이미지 좌표
            var x1 = (float)((d.X1 - padX) / scale) + tx; var y1 = (float)((d.Y1 - padY) / scale) + ty;
            var x2 = (float)((d.X2 - padX) / scale) + tx; var y2 = (float)((d.Y2 - padY) / scale) + ty;
            x1 = Math.Clamp(x1, 0, img.Width); x2 = Math.Clamp(x2, 0, img.Width);
            y1 = Math.Clamp(y1, 0, img.Height); y2 = Math.Clamp(y2, 0, img.Height);
            if (x2 - x1 < 1 || y2 - y1 < 1) continue;
            dets.Add(new Detection(x1, y1, x2, y2, d.ClassId, d.Score));
        }
        return dets;
    }

    /// <summary>입력 텐서(레터박스) 좌표계의 후보 박스. 타일 단위 NMS 까지 수행.</summary>
    private List<Detection> ParseOutput(Tensor<float> t)
    {
        var dims = t.Dimensions.ToArray();
        var list = new List<Detection>();
        if (dims.Length != 3) return list;
        int a = dims[1], b = dims[2];

        if (b == 6 && a != 6)
        {
            // [1, N, 6] end-to-end
            for (var i = 0; i < a; i++)
            {
                var conf = t[0, i, 4];
                if (conf < ConfThreshold) continue;
                list.Add(new Detection(t[0, i, 0], t[0, i, 1], t[0, i, 2], t[0, i, 3], (int)t[0, i, 5], conf));
            }
            return list;
        }

        // 채널 우선 [1, 4+nc, N] 인지 앵커 우선 [1, N, 4+nc] 인지 판별: 보통 N(8400) >> 4+nc
        var channelFirst = a < b;
        var nAnchors = channelFirst ? b : a;
        var nCh = channelFirst ? a : b;
        var nc = nCh - 4;
        if (nc <= 0) return list;

        float Get(int i, int c) => channelFirst ? t[0, c, i] : t[0, i, c];

        for (var i = 0; i < nAnchors; i++)
        {
            var best = -1; var bestScore = ConfThreshold;
            for (var c = 0; c < nc; c++)
            {
                var sc = Get(i, 4 + c);
                if (sc > bestScore) { bestScore = sc; best = c; }
            }
            if (best < 0) continue;
            float cx = Get(i, 0), cy = Get(i, 1), w = Get(i, 2), h = Get(i, 3);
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
