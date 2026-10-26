using System.IO;
using CellCounting.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace CellCounting.Services;

/// <summary>
/// 2단계 생/사 분류기(ViabiLens 방식). 검출 박스를 PatchSize×PatchSize 로 잘라 소형 CNN 에 넣는다.
/// 입력 [1,3,P,P] RGB 0~1, 출력 [1,nc] 로짓. 검출기의 클래스를 덮어쓴다.
/// </summary>
public sealed class OnnxPatchClassifier : IDisposable
{
    private readonly InferenceSession _session;
    private readonly string _inputName;
    public int PatchSize { get; }
    /// <summary>분류기 출력 인덱스 → 프로젝트 클래스 Id 매핑.</summary>
    public int[] ClassMap { get; set; } = [0, 1];
    /// <summary>박스 주변 여유 비율. 0.25 = 25% 확장.</summary>
    public float Margin { get; set; } = 0.25f;

    public OnnxPatchClassifier(string modelPath)
    {
        if (!File.Exists(modelPath)) throw new FileNotFoundException("분류기 ONNX 모델이 없습니다.", modelPath);
        _session = new InferenceSession(modelPath, new SessionOptions());
        _inputName = _session.InputMetadata.Keys.First();
        var dims = _session.InputMetadata[_inputName].Dimensions;
        PatchSize = dims.Length == 4 && dims[2] > 0 ? dims[2] : 32;
    }

    public List<Detection> Reclassify(ImageUtils.RgbBuffer img, IReadOnlyList<Detection> dets)
    {
        var p = PatchSize;
        var data = new float[3 * p * p];
        var tensor = new DenseTensor<float>(data, [1, 3, p, p]);
        var result = new List<Detection>(dets.Count);
        foreach (var d in dets)
        {
            var mw = d.Width * Margin; var mh = d.Height * Margin;
            var r = ImageUtils.ClampRect((int)(d.X1 - mw), (int)(d.Y1 - mh), (int)(d.Width + 2 * mw), (int)(d.Height + 2 * mh), img.Width, img.Height);
            ImageUtils.ResizeRegionToTensor(img, r.X, r.Y, r.Width, r.Height, data, p, p, 0, 0, p, p);
            using var res = _session.Run([NamedOnnxValue.CreateFromTensor(_inputName, tensor)]);
            var logits = res.First().AsEnumerable<float>().ToArray();
            var best = Array.IndexOf(logits, logits.Max());
            var cls = best < ClassMap.Length ? ClassMap[best] : best;
            result.Add(d with { ClassId = cls, Score = Softmax(logits, best) });
        }
        return result;
    }

    private static float Softmax(float[] logits, int idx)
    {
        var m = logits.Max();
        var sum = logits.Sum(v => MathF.Exp(v - m));
        return MathF.Exp(logits[idx] - m) / sum;
    }

    public void Dispose() => _session.Dispose();
}
