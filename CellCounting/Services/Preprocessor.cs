using CellCounting.Models;
using static CellCounting.Services.ImageUtils;

namespace CellCounting.Services;

/// <summary>
/// 라벨링 전 전처리 알고리즘(순수 함수, WPF 비의존).
///  1. <see cref="DetectChannelRoi"/>   플로우 셀 채널 벽(어두운 두 줄)을 찾아 안쪽 영역을 돌려준다.
///  2. <see cref="EstimateBackgroundFlat"/> / <see cref="EstimateBackgroundMedian"/>  배경(조명) 추정.
///  3. <see cref="Correct"/>            배경으로 나눠 조명 기울기·얼룩을 없앤다(색상 유지).
///  4. <see cref="EnhanceContrast"/>    표시 전용 대비 증폭.
///  5. <see cref="FindCandidates"/>     배경 편차 블롭으로 후보 박스를 제안한다.
/// 모든 좌표는 입력 버퍼 기준이다. 세포 지름은 20px 내외를 가정하지만 설정으로 바꿀 수 있다.
/// </summary>
public static class Preprocessor
{
    // ---------- 1. 채널 ROI ----------

    /// <summary>채널 검출 결과. <see cref="SpanPx"/> 는 여백을 빼기 전 벽 안쪽 거리(배율 자동 보정에 쓴다). 못 찾으면 Found=false, Roi=전체.</summary>
    public readonly record struct ChannelDetection(PixelRect Roi, int SpanPx, bool Found, bool Horizontal);

    /// <summary>
    /// 행(또는 열) 평균 밝기 프로파일에서 가장 어두운 두 띠(채널 벽)를 찾는다.
    /// 벽 2개를 못 찾으면 이미지 전체를 돌려준다. margin 은 벽 안쪽에서 추가로 들여오는 픽셀 수.
    /// </summary>
    public static PixelRect DetectChannelRoi(RgbBuffer img, int margin) => DetectChannel(img, margin).Roi;

    /// <summary>
    /// 채널 벽을 찾고, 벽 그림자가 채널 내부 밝기에 도달한 지점(안쪽 가장자리)을 기준으로 여백을 적용한다.
    /// 반환된 SpanPx 는 안쪽 가장자리 사이 거리로, 채널 설계 높이(µm)로 나누면 µm/px 가 된다.
    /// </summary>
    public static ChannelDetection DetectChannel(RgbBuffer img, int margin)
    {
        var (rows, cols) = Profiles(img);
        var byRow = DetectWalls(rows, img.Height);
        var byCol = DetectWalls(cols, img.Width);

        PixelRect roi; int span; bool horizontal;
        if (byRow.found && (!byCol.found || byRow.contrast >= byCol.contrast))
        { roi = new PixelRect(0, byRow.start, img.Width, byRow.end - byRow.start); span = byRow.end - byRow.start; horizontal = true; }
        else if (byCol.found)
        { roi = new PixelRect(byCol.start, 0, byCol.end - byCol.start, img.Height); span = byCol.end - byCol.start; horizontal = false; }
        else
            return new ChannelDetection(PixelRect.Full(img.Width, img.Height), 0, false, true);

        var m = Math.Max(0, margin);
        var x = roi.X + (roi.Width == img.Width ? 0 : m);
        var y = roi.Y + (roi.Height == img.Height ? 0 : m);
        var w = roi.Width - (roi.Width == img.Width ? 0 : 2 * m);
        var h = roi.Height - (roi.Height == img.Height ? 0 : 2 * m);
        if (w < 8 || h < 8) return new ChannelDetection(PixelRect.Full(img.Width, img.Height), 0, false, horizontal);
        return new ChannelDetection(new PixelRect(x, y, w, h), span, true, horizontal);
    }

    /// <summary>프로파일에서 어두운 띠(연속 구간)를 찾아 질량이 큰 두 개를 벽으로 삼는다.</summary>
    private static (bool found, int start, int end, float contrast) DetectWalls(float[] profile, int n)
    {
        if (n < 32) return (false, 0, n, 0);
        var sm = Smooth1D(profile, 2);
        var sorted = (float[])sm.Clone(); Array.Sort(sorted);
        float min = sorted[0], med = sorted[n / 2], max = sorted[n - 1];
        if (med - min < 25f) return (false, 0, n, 0);   // 벽이라 할 만큼 어두운 구간이 없다
        var thr = min + 0.3f * (med - min);

        var runs = new List<(int s, int e, float mass)>();
        var i = 0;
        while (i < n)
        {
            if (sm[i] > thr) { i++; continue; }
            var s = i; float mass = 0;
            while (i < n && sm[i] <= thr) { mass += thr - sm[i]; i++; }
            if (i - s >= 2) runs.Add((s, i, mass));
        }
        if (runs.Count < 2) return (false, 0, n, 0);
        var top2 = runs.OrderByDescending(r => r.mass).Take(2).OrderBy(r => r.s).ToList();
        var start = top2[0].e; var end = top2[1].s;
        if (end - start < n / 10) return (false, 0, n, 0);

        // 벽의 어두운 꼬리(블러)가 임계값 위에서도 한동안 이어지므로, 채널 내부 밝기 수준에 거의 닿을 때까지 안쪽으로 더 민다.
        var inner = new float[end - start]; Array.Copy(sm, start, inner, 0, inner.Length); Array.Sort(inner);
        var interior = inner[inner.Length / 2];
        var settle = interior - 0.06f * (interior - min);
        var limit = (end - start) / 4;
        var s0 = start; var e0 = end;
        while (start < s0 + limit && sm[start] < settle) start++;
        while (end > e0 - limit && sm[end - 1] < settle) end--;
        return (true, start, end, med - min + (max - min) * 0.1f);
    }

    // ---------- 2. 배경 추정 ----------

    /// <summary>
    /// 이미지 한 장에서 배경을 추정한다. 세포 지름의 2배 블록으로 축소(평균) → 3×3 중앙값 → 블러 → 원 크기로 보간.
    /// 세포는 축소 단계에서 1px 이하가 되어 중앙값에 사라진다.
    /// </summary>
    public static RgbBuffer EstimateBackgroundFlat(RgbBuffer img, int cellDiameterPx)
    {
        var block = Math.Max(8, cellDiameterPx * 2);
        var (small, sw, sh) = Downscale(img, block);
        for (var c = 0; c < 3; c++)
        {
            var plane = ExtractPlane(small, sw, sh, c);
            plane = Median3x3(plane, sw, sh);
            plane = Blur(plane, sw, sh, 1, passes: 2);
            InsertPlane(small, sw, sh, c, plane);
        }
        return UpscaleBilinear(small, sw, sh, img.Width, img.Height, block);
    }

    /// <summary>
    /// 같은 샘플의 여러 프레임(픽셀별 중앙값)으로 배경을 추정한다. 1/4 해상도에서 계산 후 보간한다.
    /// 프레임이 3장 미만이면 첫 프레임의 플랫필드 추정으로 대체한다.
    /// </summary>
    public static RgbBuffer EstimateBackgroundMedian(IReadOnlyList<RgbBuffer> frames, int cellDiameterPx)
    {
        if (frames.Count == 0) throw new ArgumentException("프레임이 없습니다.");
        if (frames.Count < 3) return EstimateBackgroundFlat(frames[0], cellDiameterPx);
        var w = frames[0].Width; var h = frames[0].Height;
        const int block = 4;
        var smalls = new List<float[]>(); var sw = 0; var sh = 0;
        foreach (var f in frames)
        {
            if (f.Width != w || f.Height != h) continue;
            var (s, a, b) = Downscale(f, block);
            sw = a; sh = b; smalls.Add(s);
        }
        if (smalls.Count < 3) return EstimateBackgroundFlat(frames[0], cellDiameterPx);

        var n = smalls.Count;
        var med = new float[sw * sh * 3];
        var tmp = new float[n];
        for (var i = 0; i < med.Length; i++)
        {
            for (var k = 0; k < n; k++) tmp[k] = smalls[k][i];
            Array.Sort(tmp);
            med[i] = (n & 1) == 1 ? tmp[n / 2] : 0.5f * (tmp[n / 2 - 1] + tmp[n / 2]);
        }
        // 잔여 세포 흔적/잡음 제거
        var r = Math.Max(1, cellDiameterPx / (2 * block));
        for (var c = 0; c < 3; c++)
        {
            var plane = ExtractPlane(med, sw, sh, c);
            plane = Blur(plane, sw, sh, r, passes: 2);
            InsertPlane(med, sw, sh, c, plane);
        }
        return UpscaleBilinear(med, sw, sh, w, h, block);
    }

    // ---------- 3. 보정 ----------

    /// <summary>
    /// out = in × (bg 평균 / bg). 채널별로 나누므로 배경이 균일한 평균색이 되고 세포의 색(파란 사체 등)은 유지된다.
    /// bg 가 이미지보다 크면 (x,y) 오프셋 위치를 참조한다(전체 프레임 배경에 크롭 적용).
    /// </summary>
    public static RgbBuffer Correct(RgbBuffer img, RgbBuffer bg, int bgOffsetX = 0, int bgOffsetY = 0)
    {
        var w = img.Width; var h = img.Height;
        // 배경 평균: 바이트 합이라 정수로 더하면 행을 어떤 순서로 처리해도 결과가 같다(병렬화해도 비트 단위로 동일).
        long s0 = 0, s1 = 0, s2 = 0;
        var gate = new object();
        Parallel.For(0, h, () => (a: 0L, b: 0L, c: 0L), (y, _, acc) =>
        {
            var by = Math.Clamp(y + bgOffsetY, 0, bg.Height - 1);
            for (var x = 0; x < w; x++)
            {
                var bx = Math.Clamp(x + bgOffsetX, 0, bg.Width - 1);
                var o = (by * bg.Width + bx) * 3;
                acc.a += bg.Data[o]; acc.b += bg.Data[o + 1]; acc.c += bg.Data[o + 2];
            }
            return acc;
        }, acc => { lock (gate) { s0 += acc.a; s1 += acc.b; s2 += acc.c; } });
        var cnt = (long)w * h;
        double[] sum = [s0, s1, s2];
        var mean = new float[3];
        for (var c = 0; c < 3; c++) mean[c] = (float)(sum[c] / Math.Max(1, cnt));

        var dst = new byte[w * h * 3];
        // 큰 이미지에서 배경이 이미지를 온전히 덮으면(보통의 경우) 나눗셈을 표로 바꾼다.
        // 표의 각 칸은 아래 일반 경로와 같은 식으로 채우므로 결과가 비트 단위로 같다.
        var bgCovers = bgOffsetX >= 0 && bgOffsetY >= 0 && bgOffsetX + w <= bg.Width && bgOffsetY + h <= bg.Height;
        if (bgCovers && (long)w * h >= 1 << 18)
        {
            var lut = new byte[3][];
            for (var c = 0; c < 3; c++)
            {
                var t = new byte[65536];
                for (var bv = 0; bv < 256; bv++)
                {
                    var b = Math.Max(1f, (byte)bv);
                    for (var iv = 0; iv < 256; iv++)
                    {
                        var v = (byte)iv * mean[c] / b;
                        t[(bv << 8) | iv] = (byte)Math.Clamp(v + 0.5f, 0, 255);
                    }
                }
                lut[c] = t;
            }
            byte[] l0 = lut[0], l1 = lut[1], l2 = lut[2];
            var src = img.Data; var bgd = bg.Data; var bgw = bg.Width;
            Parallel.For(0, h, y =>
            {
                var oi = y * w * 3; var ob = ((y + bgOffsetY) * bgw + bgOffsetX) * 3; var end = oi + w * 3;
                for (; oi < end; oi += 3, ob += 3)
                {
                    dst[oi] = l0[(bgd[ob] << 8) | src[oi]];
                    dst[oi + 1] = l1[(bgd[ob + 1] << 8) | src[oi + 1]];
                    dst[oi + 2] = l2[(bgd[ob + 2] << 8) | src[oi + 2]];
                }
            });
            return new RgbBuffer { Data = dst, Width = w, Height = h };
        }
        Parallel.For(0, h, y =>
        {
            var by = Math.Clamp(y + bgOffsetY, 0, bg.Height - 1);
            for (var x = 0; x < w; x++)
            {
                var bx = Math.Clamp(x + bgOffsetX, 0, bg.Width - 1);
                var oi = (y * w + x) * 3; var ob = (by * bg.Width + bx) * 3;
                for (var c = 0; c < 3; c++)
                {
                    var b = Math.Max(1f, bg.Data[ob + c]);
                    var v = img.Data[oi + c] * mean[c] / b;
                    dst[oi + c] = (byte)Math.Clamp(v + 0.5f, 0, 255);
                }
            }
        });
        return new RgbBuffer { Data = dst, Width = w, Height = h };
    }

    // ---------- 4. 표시용 대비 ----------

    /// <summary>
    /// 배경 중앙값을 기준으로 편차를 gain 배 키운다(표시 전용). 각 픽셀의 RGB 를 같은 비율로 조정해 색조를 유지한다.
    /// </summary>
    public static RgbBuffer EnhanceContrast(RgbBuffer img, double gain)
    {
        if (gain <= 1.0001) return img;
        var lum = Luminance(img);
        var sorted = (float[])lum.Clone(); Array.Sort(sorted);
        var med = sorted[sorted.Length / 2];
        var dst = new byte[img.Data.Length];
        for (var i = 0; i < lum.Length; i++)
        {
            var l = lum[i];
            var target = (float)(med + (l - med) * gain);
            var f = l < 1f ? 1f : Math.Max(0f, target) / l;
            var o = i * 3;
            for (var c = 0; c < 3; c++) dst[o + c] = (byte)Math.Clamp(img.Data[o + c] * f + 0.5f, 0, 255);
        }
        return new RgbBuffer { Data = dst, Width = img.Width, Height = img.Height };
    }

    // ---------- 5. 후보 박스 ----------

    /// <summary>
    /// 배경 보정된 이미지에서 밝기 편차가 큰 블롭을 찾아 후보 박스를 만든다.
    /// 분류 규칙(제안일 뿐이다):
    ///   크기 &lt; 0.6×지름 → debris, &gt; 1.8×지름 → cluster,
    ///   그 외는 색으로 판정한다. 트리판블루에 염색된 죽은 세포는 파란 색소가 세포질을 채워
    ///   중심의 파랑 비율 B/(R+G) 이 배경보다 높고 R 채널(염료 흡수 피크 ≈600nm)이 크게 떨어진다.
    ///   산 세포는 어두운 테두리와 회색 중심이라 배경보다 어둡지만 파랑 비율은 배경 이하다.
    ///   deadBlueRatioDelta ≤ 0 이면 예전 밝기 규칙(중심이 어두우면 dead)으로 되돌아간다.
    /// </summary>
    public static List<Detection> FindCandidates(RgbBuffer img, int cellDiameterPx, double sensitivity,
        int liveClass = 0, int deadClass = 1, int clusterClass = 2, int debrisClass = 3,
        double deadBlueRatioDelta = 0.04, double deadRedDrop = 0.10, double brightCoreMin = 0, double minSizePx = 0, double maxSizePx = 0, int paddingPx = 1)
        => FindCandidates(img, cellDiameterPx, sensitivity, out _, liveClass, deadClass, clusterClass, debrisClass, deadBlueRatioDelta, deadRedDrop, brightCoreMin, minSizePx, maxSizePx, paddingPx);

    /// <summary>
    /// 후보 검출의 부가 정보. <see cref="CellSizePx"/> 는 크기 분류와 분리에 실제로 쓴 세포 박스 크기,
    /// <see cref="AutoSize"/> 는 그것을 이미지에서 추정했는지(false 면 설정한 지름을 그대로 썼다), <see cref="Split"/> 는 여러 세포로 나눈 덩어리 수.
    /// </summary>
    public readonly record struct CandidateInfo(double CellSizePx, bool AutoSize, int Split);

    /// <summary>
    /// 후보 검출 본체. 설정한 지름이 실제와 달라도 동작하도록 두 가지를 한다.
    ///  (1) 세포 크기 자동 추정: 대비가 뚜렷한 블롭이 8개 이상이면 그 박스 긴 변의 중앙값을 기준 크기로 쓴다.
    ///      지름 설정이 작으면 멀쩡한 단일 세포가 전부 cluster 가 되던 문제를 막는다.
    ///  (2) 인접 세포 분리: 한 덩어리 안에 세포 중심(국소 최대)이 여러 개면 중심마다 박스를 따로 만든다.
    ///      가까이 있는 세포들이 블러된 마스크에서 이어져 cluster 하나로 잡히던 문제를 막는다.
    /// </summary>
    /// minSizePx / maxSizePx &gt; 0 이면 그 범위를 벗어난 후보(박스 긴 변 기준)는 제안하지 않는다.
    /// 생/사 규칙: brightCoreMin &gt; 0 이면 밝은 중심 규칙(위상차), 아니면 deadBlueRatioDelta &gt; 0 일 때 색 규칙(명시야 트리판블루),
    /// 둘 다 아니면 고리 회복 밝기 규칙.
    public static List<Detection> FindCandidates(RgbBuffer img, int cellDiameterPx, double sensitivity, out CandidateInfo info,
        int liveClass = 0, int deadClass = 1, int clusterClass = 2, int debrisClass = 3,
        double deadBlueRatioDelta = 0.04, double deadRedDrop = 0.10, double brightCoreMin = 0, double minSizePx = 0, double maxSizePx = 0, int paddingPx = 1)
    {
        var w = img.Width; var h = img.Height;
        var d = Math.Max(6, cellDiameterPx);
        var lum = Luminance(img);
        var useColor = deadBlueRatioDelta > 0 && brightCoreMin <= 0;

        // 잔차 = 밝기 - 국소 배경. 보정이 안 된 이미지에서도 동작하도록 넓은 블러로 국소 배경을 잡되,
        // 세포 자체가 평균을 끌어내리지 않도록 1차 잔차가 큰 픽셀을 뺀 가중 평균(normalized convolution)으로 다시 구한다.
        var local = Blur(lum, w, h, d * 2, passes: 2);
        var res = new float[lum.Length];
        for (var i = 0; i < res.Length; i++) res[i] = lum[i] - local[i];
        float[] wgt, den;
        {
            var (_, mad0) = MedianMad(res);
            var cut = 3f * Math.Max(0.5f, 1.4826f * mad0);
            wgt = new float[lum.Length]; var wl = new float[lum.Length];
            for (var i = 0; i < lum.Length; i++) { var keep = Math.Abs(res[i]) < cut ? 1f : 0f; wgt[i] = keep; wl[i] = lum[i] * keep; }
            var num = Blur(wl, w, h, d * 2, passes: 2); den = Blur(wgt, w, h, d * 2, passes: 2);
            for (var i = 0; i < res.Length; i++) res[i] = lum[i] - (den[i] > 0.05f ? num[i] / den[i] : local[i]);
        }

        // 색 규칙용 채널별 국소 배경(같은 가중 평균). BGR 순서.
        float[][]? bgChan = null;
        if (useColor)
        {
            bgChan = new float[3][];
            for (var c = 0; c < 3; c++)
            {
                var plane = new float[lum.Length]; var wplane = new float[lum.Length];
                for (var i = 0; i < lum.Length; i++) { var v = img.Data[i * 3 + c]; plane[i] = v; wplane[i] = v * wgt[i]; }
                var num = Blur(wplane, w, h, d * 2, passes: 2); var fallback = Blur(plane, w, h, d * 2, passes: 2);
                for (var i = 0; i < lum.Length; i++) num[i] = den[i] > 0.05f ? num[i] / den[i] : fallback[i];
                bgChan[c] = num;
            }
        }

        var abs = new float[res.Length];
        for (var i = 0; i < res.Length; i++) abs[i] = Math.Abs(res[i]);
        var energy = Blur(abs, w, h, Math.Max(1, d / 5), passes: 3);

        var (med, mad) = MedianMad(energy);
        var noise = Math.Max(0.5f, 1.4826f * mad);
        var thr = med + (float)sensitivity * noise;
        var (rmed, rmad) = MedianMad(res);
        var resNoise = Math.Max(0.5f, 1.4826f * rmad);
        var darkThr = -(2.5f * resNoise);
        var tightThr = 4f * resNoise;   // 블러된 에너지 마스크는 세포보다 넓으므로, 박스는 잔차가 뚜렷한 픽셀로 조인다

        // 밝기 변화의 가파름(픽셀당). 세포 경계는 급격하고 세포 둘레의 그림자는 완만해서, 박스 윤곽은 이것으로 잡는다.
        var grad = Gradient(lum, w, h);
        var (gmed, gmad) = MedianMad(grad);
        var gradFloor = gmed + 4f * Math.Max(0.5f, 1.4826f * gmad);

        var mask = new bool[res.Length];
        for (var i = 0; i < mask.Length; i++) mask[i] = energy[i] > thr;

        // ---- 1단계: 연결 성분 수집 (픽셀 목록 포함) ----
        var comps = new List<(List<int> px, float peak, int lx1, int ly1, int lx2, int ly2, int x1, int y1, int x2, int y2)>();
        var visited = new bool[mask.Length];
        var stack = new Stack<int>();
        var minSide = Math.Max(3, (int)(d * 0.35));
        for (var start = 0; start < mask.Length; start++)
        {
            if (!mask[start] || visited[start]) continue;
            int lx1 = w, ly1 = h, lx2 = -1, ly2 = -1;   // 느슨한(마스크) 박스
            int x1 = w, y1 = h, x2 = -1, y2 = -1;       // 조인 박스
            float peak = 0; var px = new List<int>();
            stack.Push(start); visited[start] = true;
            while (stack.Count > 0)
            {
                var p = stack.Pop();
                var qx = p % w; var qy = p / w;
                px.Add(p);
                if (qx < lx1) lx1 = qx; if (qx > lx2) lx2 = qx; if (qy < ly1) ly1 = qy; if (qy > ly2) ly2 = qy;
                if (abs[p] > tightThr) { if (qx < x1) x1 = qx; if (qx > x2) x2 = qx; if (qy < y1) y1 = qy; if (qy > y2) y2 = qy; }
                if (energy[p] > peak) peak = energy[p];
                if (qx > 0 && mask[p - 1] && !visited[p - 1]) { visited[p - 1] = true; stack.Push(p - 1); }
                if (qx < w - 1 && mask[p + 1] && !visited[p + 1]) { visited[p + 1] = true; stack.Push(p + 1); }
                if (qy > 0 && mask[p - w] && !visited[p - w]) { visited[p - w] = true; stack.Push(p - w); }
                if (qy < h - 1 && mask[p + w] && !visited[p + w]) { visited[p + w] = true; stack.Push(p + w); }
            }
            if (x2 < 0) { x1 = lx1; y1 = ly1; x2 = lx2; y2 = ly2; }   // 뚜렷한 픽셀이 없으면 느슨한 박스
            if (lx1 <= 1 || ly1 <= 1 || lx2 >= w - 2 || ly2 >= h - 2) continue;   // 크롭 경계에 닿은 블롭(벽 꼬리, 잘린 세포)은 제안하지 않는다
            comps.Add((px, peak, lx1, ly1, lx2, ly2, x1, y1, x2, y2));
        }

        // ---- 2단계: 세포 크기 추정. 대비가 강한 절반의 블롭에서 긴 변의 중앙값(합쳐진 덩어리는 소수라 중앙값에 영향이 작다) ----
        // scale 은 뚜렷한 픽셀 범위 기준(분리에 사용), cellSize 는 윤곽에 맞춘 박스 기준(크기 분류와 표시에 사용)이다.
        double scale = d, cellSize = d; var auto = false;
        {
            var sized = comps.Select(c => (side: Math.Max(c.x2 - c.x1 + 1, c.y2 - c.y1 + 1), c.peak, c.px, box: (c.x1, c.y1, c.x2, c.y2))).Where(c => c.side >= minSide).ToList();
            if (sized.Count >= 8)
            {
                var peakMed = sized.Select(c => c.peak).OrderBy(v => v).ElementAt(sized.Count / 2);
                var strongest = sized.Where(c => c.peak >= peakMed).ToList();
                var strong = strongest.Select(c => (double)c.side).OrderBy(v => v).ToList();
                if (strong.Count >= 4)
                {
                    scale = strong[strong.Count / 2]; auto = true;
                    var fitted = strongest.Select(c => { var f = FitBox(c.px, grad, gradFloor, res, w, tightThr, SingleEdge, c.box); return (double)Math.Max(f.x2 - f.x1 + 1, f.y2 - f.y1 + 1); }).OrderBy(v => v).ToList();
                    cellSize = fitted[fitted.Count / 2];
                }
            }
        }

        // ---- 3단계: 덩어리 분리 + 분류 ----
        // 세포 중심을 찾는 지도: 구멍을 메운 마스크의 거리 변환(가장 가까운 배경까지의 거리).
        // 밝기와 무관하게 형태만 보므로 테두리만 어두운 고리 모양 세포도 중심 하나가 되고,
        // 땅콩 모양으로 이어진 두 세포는 봉우리 두 개와 그 사이의 골(잘록한 목)로 나타난다.
        // 검출용 마스크(energy)는 세포 지름만큼 번져 있어 가까운 세포들이 목 없이 한 덩어리가 된다.
        // 분리에는 훨씬 덜 번진 "몸통" 마스크를 쓴다: 뚜렷한 잔차를 세포 크기의 1/10 반경으로만 이어 붙인 것.
        var bodySoft = Blur(abs, w, h, Math.Max(1, (int)(scale / 10)), passes: 2);
        var body = new bool[mask.Length];
        var bodyThr = 0.7f * tightThr;
        for (var i = 0; i < body.Length; i++) body[i] = mask[i] && bodySoft[i] > bodyThr;
        var dt = DistanceTransform(FillHoles(body, w, h), w, h);
        var sep = Math.Max(4.0, 0.6 * scale);           // 서로 다른 세포 중심 사이의 최소 거리(맞닿은 세포도 중심은 지름만큼 떨어져 있다)
        var result = new List<Detection>();
        var splitCount = 0;

        foreach (var c in comps)
        {
            var side0 = Math.Max(c.x2 - c.x1 + 1, c.y2 - c.y1 + 1);
            var boxes = new List<(List<int> px, int x1, int y1, int x2, int y2)>();
            if (side0 > 1.3 * scale)
            {
                // 세포 중심 후보: 거리 변환이 큰 순으로 고르되, 이미 고른 중심과 sep 이상 떨어져 있고
                // 그 중심까지 가는 직선 위에 골(두 봉우리 중 낮은 쪽의 85% 미만)이 있어야 별개의 세포로 본다.
                // 골이 없으면 같은 세포의 능선 위 점이다(길쭉한 세포, 두 세포 사이의 목).
                float maxDt = 0;
                foreach (var p in c.px) if (dt[p] > maxDt) maxDt = dt[p];
                var peakMin = Math.Max(2f, 0.35f * maxDt);
                var cand = c.px.Where(p => dt[p] >= peakMin).OrderByDescending(p => dt[p]).ToList();
                var centers = new List<(int x, int y)>();
                foreach (var p in cand)
                {
                    int qx = p % w, qy = p / w; var ok = true;
                    foreach (var (cx0, cy0) in centers)
                    {
                        var dist = Math.Sqrt((qx - cx0) * (double)(qx - cx0) + (qy - cy0) * (double)(qy - cy0));
                        if (dist < sep) { ok = false; break; }
                        var lower = Math.Min(dt[p], dt[cy0 * w + cx0]); var minOnLine = float.MaxValue;
                        var steps = (int)Math.Ceiling(dist);
                        for (var k = 1; k < steps; k++)
                        {
                            var lx = (int)Math.Round(qx + (cx0 - qx) * (double)k / steps); var ly = (int)Math.Round(qy + (cy0 - qy) * (double)k / steps);
                            var v = dt[ly * w + lx]; if (v < minOnLine) minOnLine = v;
                        }
                        if (minOnLine >= 0.85f * lower) { ok = false; break; }
                    }
                    if (ok) { centers.Add((qx, qy)); if (centers.Count > 12) break; }
                }
                if (centers.Count >= 2 && centers.Count <= 12)
                {
                    // 뚜렷한 픽셀을 가장 가까운 중심에 배정해 중심마다 박스를 만든다
                    var bb = centers.Select(_ => (px: new List<int>(), x1: w, y1: h, x2: -1, y2: -1)).ToArray();
                    foreach (var p in c.px)
                    {
                        int qx = p % w, qy = p / w; var best = 0; var bestD = double.MaxValue;
                        for (var k = 0; k < centers.Count; k++)
                        {
                            var dd = (qx - centers[k].x) * (double)(qx - centers[k].x) + (qy - centers[k].y) * (double)(qy - centers[k].y);
                            if (dd < bestD) { bestD = dd; best = k; }
                        }
                        ref var r0 = ref bb[best]; r0.px.Add(p);
                        if (abs[p] <= tightThr) continue;
                        if (qx < r0.x1) r0.x1 = qx; if (qx > r0.x2) r0.x2 = qx; if (qy < r0.y1) r0.y1 = qy; if (qy > r0.y2) r0.y2 = qy;
                    }
                    foreach (var r0 in bb) if (r0.x2 >= 0) boxes.Add(r0);
                    if (boxes.Count >= 2) splitCount++; else boxes.Clear();
                }
            }
            if (boxes.Count == 0) boxes.Add((c.px, c.x1, c.y1, c.x2, c.y2));

            foreach (var b0 in boxes)
            {
                var rawSide = Math.Max(b0.x2 - b0.x1 + 1, b0.y2 - b0.y1 + 1);
                // 여러 세포가 뭉친 덩어리는 세포마다 진하기가 달라 낮은 기준을 써야 옅은 세포가 빠지지 않는다
                var (x1, y1, x2, y2) = FitBox(b0.px, grad, gradFloor, res, w, tightThr, rawSide > scale * 1.8 ? ClusterEdge : SingleEdge, (b0.x1, b0.y1, b0.x2, b0.y2));
                var bw = x2 - x1 + 1; var bh = y2 - y1 + 1;
                var side = Math.Max(bw, bh);
                var pad = Math.Max(paddingPx, -(Math.Min(bw, bh) - 3) / 2);   // 음수 여백이어도 박스가 3px 아래로 줄지 않게
                // 크기 제한. 사용자가 지정한 값은 화면에 보이는 박스(여백 포함)의 긴 변에 적용한다. 0 이면 자동 기준.
                var shown = side + 2 * pad;
                if (minSizePx > 0 ? shown < minSizePx : rawSide < minSide) continue;
                if (maxSizePx > 0 ? shown > maxSizePx : rawSide > Math.Max(d, scale) * 4) continue;

                int cls;
                if (side < cellSize * 0.6) cls = debrisClass;
                else if (side > cellSize * 1.8) cls = clusterClass;
                else if (brightCoreMin > 0)
                {
                    // 밝은 중심 규칙(위상차): 박스 중심 60% 영역에서 3×3 평균 상대 밝기(국소 배경 대비)의 최댓값.
                    // 살아 있는 세포는 굴절로 생기는 밝은 점이 중심에 있고, 죽은 세포는 전체가 어둡다.
                    var mx = (x1 + x2) / 2.0; var my = (y1 + y2) / 2.0;
                    var hw = Math.Max(1.0, bw * 0.3); var hh = Math.Max(1.0, bh * 0.3);
                    int ax = Math.Max(1, (int)(mx - hw)), bx = Math.Min(w - 2, (int)(mx + hw));
                    int ay = Math.Max(1, (int)(my - hh)), by = Math.Min(h - 2, (int)(my + hh));
                    var best = float.MinValue;
                    for (var yy = ay; yy <= by; yy++)
                        for (var xx = ax; xx <= bx; xx++)
                        {
                            float acc = 0;
                            for (var dy = -1; dy <= 1; dy++)
                                for (var dx = -1; dx <= 1; dx++)
                                {
                                    var p = (yy + dy) * w + xx + dx;
                                    acc += res[p] / Math.Max(1f, lum[p] - res[p]);   // (밝기 − 배경) / 배경
                                }
                            if (acc > best) best = acc;
                        }
                    cls = best / 9f >= brightCoreMin ? liveClass : deadClass;
                }
                else if (bgChan != null)
                {
                    // 색 규칙(기본): 중심(한 변의 1/5 반경)의 파랑 비율 B/(R+G) 과 R 채널을 국소 배경과 비교한다.
                    // 실제 샘플 측정: 산 세포 Δ비율 −0.08~+0.03 / 죽은 세포 +0.06~+0.24, 죽은 세포 R 감소 16~44%.
                    var cx = (x1 + x2) / 2; var cy = (y1 + y2) / 2; var r = Math.Max(1, side / 5);
                    float cB = 0, cG = 0, cR = 0, bB = 0, bG = 0, bR = 0; var n = 0;
                    for (var yy = Math.Max(0, cy - r); yy <= Math.Min(h - 1, cy + r); yy++)
                        for (var xx = Math.Max(0, cx - r); xx <= Math.Min(w - 1, cx + r); xx++)
                        {
                            var p = yy * w + xx; n++;
                            cB += img.Data[p * 3]; cG += img.Data[p * 3 + 1]; cR += img.Data[p * 3 + 2];
                            bB += bgChan[0][p]; bG += bgChan[1][p]; bR += bgChan[2][p];
                        }
                    var ratioC = cB / Math.Max(1f, cR + cG); var ratioB = bB / Math.Max(1f, bR + bG);
                    var redDrop = (bR - cR) / Math.Max(1f, bR);
                    cls = n > 0 && ratioC - ratioB > deadBlueRatioDelta && redDrop > deadRedDrop ? deadClass : liveClass;
                }
                else
                {
                    // 밝기 규칙(색 규칙을 끈 경우, 예: 무염색/단색 영상):
                    // 살아있는 세포(명시야): 어두운 테두리 + 상대적으로 밝은 중심. 트리판블루 사체: 테두리와 중심이 모두 어둡다.
                    // 중심과 가장 어두운 동심원 고리의 잔차를 비교해, 중심이 고리 대비 배경 쪽으로 충분히 회복되면 live.
                    var cx = (x1 + x2) / 2.0; var cy = (y1 + y2) / 2.0;
                    var maxR = Math.Max(2, side / 2);
                    var sum = new float[maxR + 1]; var cnt = new int[maxR + 1];
                    for (var yy = Math.Max(0, y1); yy <= Math.Min(h - 1, y2); yy++)
                        for (var xx = Math.Max(0, x1); xx <= Math.Min(w - 1, x2); xx++)
                        {
                            var ri = (int)Math.Round(Math.Sqrt((xx - cx) * (xx - cx) + (yy - cy) * (yy - cy)));
                            if (ri <= maxR) { sum[ri] += res[yy * w + xx]; cnt[ri]++; }
                        }
                    var center = (sum[0] + sum[1]) / Math.Max(1, cnt[0] + cnt[1]);
                    var ring = float.MaxValue;
                    for (var ri = 2; ri <= maxR; ri++) if (cnt[ri] > 0) ring = Math.Min(ring, sum[ri] / cnt[ri]);
                    // 고리가 어둡지 않으면(밝은 블롭) live, 고리가 어두우면 중심이 가장 어두운 고리에서 배경 쪽으로 30% 이상 회복돼야 live
                    cls = ring > darkThr || center - ring > 0.3f * -ring ? liveClass : deadClass;
                }
                var conf = Math.Clamp(0.3f + 0.1f * (c.peak / thr), 0.3f, 0.9f);
                result.Add(new Detection(
                    Math.Max(0, x1 - pad), Math.Max(0, y1 - pad), Math.Min(w, x2 + 1 + pad), Math.Min(h, y2 + 1 + pad), cls, conf));
            }
        }
        info = new CandidateInfo(cellSize, auto, splitCount);
        return result;
    }

    /// <summary>박스 경계로 볼 진하기(그 세포의 진한 부분 대비 비율). 단일 세포는 윤곽의 중간쯤, 뭉친 덩어리는 더 낮게.</summary>
    private const float SingleEdge = 0.4f, ClusterEdge = 0.2f;

    /// <summary>
    /// 블롭의 픽셀에서 세포 윤곽에 맞는 박스를 구한다. 밝기가 급격히 변하는 픽셀(경계)의 범위를 쓴다.
    /// 실제 샘플의 세포는 어두운 중심 + 밝은 고리이고 둘레에 세포의 2배쯤 되는 진한 그림자가 있어, 밝기로는 그림자와 세포를 나눌 수 없다.
    /// 경계가 흐려 가파른 픽셀이 없으면 그 세포 자신의 진하기에 비례한 기준으로 대신한다. 그것도 안 되면 raw 를 그대로 돌려준다.
    /// </summary>
    private static (int x1, int y1, int x2, int y2) FitBox(List<int> px, float[] grad, float gradFloor, float[] res, int w, float floor, float edge, (int x1, int y1, int x2, int y2) raw)
    {
        // 어두운 테두리나 몸통이 윤곽을 정한다. 위상차의 밝은 헤일로는 세포 바깥이므로 뺀다.
        // 어두운 부분이 한쪽에만 있는 밝은 세포(그림자)라면 윤곽이 아니므로 밝기 편차 전체를 쓴다.
        if (Extent(p => grad[p], gradFloor) is { } sharp && sharp.x2 - sharp.x1 >= 2 && sharp.y2 - sharp.y1 >= 2) return sharp;
        var all = Extent(p => Math.Abs(res[p]), floor);
        var dark = Extent(p => -res[p], floor);
        if (all is not { } a) return raw;
        return dark is { } k && k.x2 - k.x1 + 1 >= 0.6 * (a.x2 - a.x1 + 1) && k.y2 - k.y1 + 1 >= 0.6 * (a.y2 - a.y1 + 1) ? k : a;

        (int x1, int y1, int x2, int y2)? Extent(Func<int, float> contrast, float floor)
        {
            var vals = px.Select(contrast).Where(v => v > floor).OrderBy(v => v).ToList();
            if (vals.Count == 0) return null;
            var thr = Math.Max(floor, edge * vals[(int)(vals.Count * 0.9)]);
            var left = px.Where(p => contrast(p) > thr).ToHashSet();
            var parts = new List<(int n, int x1, int y1, int x2, int y2)>();
            var st = new Stack<int>();
            foreach (var s in px)
            {
                if (!left.Remove(s)) continue;
                st.Push(s);
                int n = 0, x1 = int.MaxValue, y1 = int.MaxValue, x2 = -1, y2 = -1;
                while (st.Count > 0)
                {
                    var p = st.Pop(); var x = p % w; var y = p / w; n++;
                    x1 = Math.Min(x1, x); x2 = Math.Max(x2, x); y1 = Math.Min(y1, y); y2 = Math.Max(y2, y);
                    for (var dy = -1; dy <= 1; dy++)
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            if (x + dx < 0 || x + dx >= w) continue;
                            var q = p + dy * w + dx;
                            if (left.Remove(q)) st.Push(q);
                        }
                }
                parts.Add((n, x1, y1, x2, y2));
            }
            if (parts.Count == 0) return null;
            // 끊긴 테두리 조각은 합치고, 가장 큰 조각의 15% 도 안 되는 잡티는 버린다
            var keep = parts.Where(q => q.n >= 0.15 * parts.Max(m => m.n)).ToList();
            return (keep.Min(q => q.x1), keep.Min(q => q.y1), keep.Max(q => q.x2), keep.Max(q => q.y2));
        }
    }

    /// <summary>중앙 차분 기울기의 크기(가장자리 픽셀은 0).</summary>
    private static float[] Gradient(float[] lum, int w, int h)
    {
        var g = new float[lum.Length];
        for (var y = 1; y < h - 1; y++)
            for (var x = 1; x < w - 1; x++)
            {
                var p = y * w + x; var gx = (lum[p + 1] - lum[p - 1]) / 2; var gy = (lum[p + w] - lum[p - w]) / 2;
                g[p] = MathF.Sqrt(gx * gx + gy * gy);
            }
        return g;
    }

    /// <summary>검증용: 박스 외곽선을 버퍼에 그린다(원본은 바꾸지 않음).</summary>
    public static RgbBuffer DrawBoxes(RgbBuffer img, IEnumerable<Detection> dets, Func<int, (byte R, byte G, byte B)> color)
    {
        var data = (byte[])img.Data.Clone();
        var w = img.Width; var h = img.Height;
        foreach (var d in dets)
        {
            var (r, g, b) = color(d.ClassId);
            int x1 = Math.Clamp((int)d.X1, 0, w - 1), x2 = Math.Clamp((int)d.X2 - 1, 0, w - 1);
            int y1 = Math.Clamp((int)d.Y1, 0, h - 1), y2 = Math.Clamp((int)d.Y2 - 1, 0, h - 1);
            for (var x = x1; x <= x2; x++) { Set(x, y1); Set(x, y2); }
            for (var y = y1; y <= y2; y++) { Set(x1, y); Set(x2, y); }
            void Set(int x, int y) { var o = (y * w + x) * 3; data[o] = b; data[o + 1] = g; data[o + 2] = r; }
        }
        return new RgbBuffer { Data = data, Width = w, Height = h };
    }

    // ---------- 내부 유틸 ----------

    /// <summary>마스크 안의 구멍(테두리에서 닿을 수 없는 배경)을 메운 복사본.</summary>
    private static bool[] FillHoles(bool[] mask, int w, int h)
    {
        var outside = new bool[mask.Length];
        var st = new Stack<int>();
        void Seed(int p) { if (!mask[p] && !outside[p]) { outside[p] = true; st.Push(p); } }
        for (var x = 0; x < w; x++) { Seed(x); Seed((h - 1) * w + x); }
        for (var y = 0; y < h; y++) { Seed(y * w); Seed(y * w + w - 1); }
        while (st.Count > 0)
        {
            var p = st.Pop(); var x = p % w; var y = p / w;
            if (x > 0) Seed(p - 1); if (x < w - 1) Seed(p + 1); if (y > 0) Seed(p - w); if (y < h - 1) Seed(p + w);
        }
        var solid = new bool[mask.Length];
        for (var i = 0; i < solid.Length; i++) solid[i] = !outside[i];
        return solid;
    }

    /// <summary>2-패스 챔퍼 거리 변환(가중치 1, √2): 마스크 안 각 픽셀에서 가장 가까운 배경까지의 근사 거리.</summary>
    private static float[] DistanceTransform(bool[] mask, int w, int h)
    {
        const float D1 = 1f, D2 = 1.41421356f, Inf = 1e9f;
        var d = new float[mask.Length];
        for (var i = 0; i < d.Length; i++) d[i] = mask[i] ? Inf : 0f;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var p = y * w + x; var v = d[p]; if (v == 0f) continue;
                if (x == 0 || y == 0 || x == w - 1 || y == h - 1) v = Math.Min(v, D1);   // 이미지 가장자리는 배경으로 본다
                if (x > 0) v = Math.Min(v, d[p - 1] + D1);
                if (y > 0)
                {
                    v = Math.Min(v, d[p - w] + D1);
                    if (x > 0) v = Math.Min(v, d[p - w - 1] + D2);
                    if (x < w - 1) v = Math.Min(v, d[p - w + 1] + D2);
                }
                d[p] = v;
            }
        for (var y = h - 1; y >= 0; y--)
            for (var x = w - 1; x >= 0; x--)
            {
                var p = y * w + x; var v = d[p]; if (v == 0f) continue;
                if (x < w - 1) v = Math.Min(v, d[p + 1] + D1);
                if (y < h - 1)
                {
                    v = Math.Min(v, d[p + w] + D1);
                    if (x < w - 1) v = Math.Min(v, d[p + w + 1] + D2);
                    if (x > 0) v = Math.Min(v, d[p + w - 1] + D2);
                }
                d[p] = v;
            }
        return d;
    }

    public static float[] Luminance(RgbBuffer img)
    {
        var n = img.Width * img.Height;
        var l = new float[n];
        var d = img.Data; var w = img.Width;
        Parallel.For(0, img.Height, y =>
        {
            var end = (y + 1) * w;
            for (var i = y * w; i < end; i++)
            {
                var o = i * 3;
                l[i] = 0.114f * d[o] + 0.587f * d[o + 1] + 0.299f * d[o + 2];   // BGR
            }
        });
        return l;
    }

    /// <summary>
    /// 행·열 평균 밝기를 이미지에서 바로 구한다. 전체 밝기 배열을 따로 만들지 않는다.
    /// 더하는 순서가 Luminance → RowProfile/ColProfile 과 같아서 결과도 비트 단위로 같다
    /// (행은 x 순서, 열은 y 순서. 열은 서로 독립인 열 묶음 단위로만 병렬화한다).
    /// </summary>
    private static (float[] rows, float[] cols) Profiles(RgbBuffer img)
    {
        var w = img.Width; var h = img.Height; var d = img.Data;
        var rows = new float[h]; var cols = new float[w];
        Parallel.For(0, h, y =>
        {
            float s = 0; var o = y * w * 3; var end = o + w * 3;
            for (; o < end; o += 3) s += 0.114f * d[o] + 0.587f * d[o + 1] + 0.299f * d[o + 2];
            rows[y] = s / w;
        });
        const int strip = 128;
        Parallel.For(0, (w + strip - 1) / strip, k =>
        {
            var x0 = k * strip; var x1 = Math.Min(w, x0 + strip);
            for (var y = 0; y < h; y++)
            {
                var o = (y * w + x0) * 3;
                for (var x = x0; x < x1; x++, o += 3) cols[x] += 0.114f * d[o] + 0.587f * d[o + 1] + 0.299f * d[o + 2];
            }
            for (var x = x0; x < x1; x++) cols[x] /= h;
        });
        return (rows, cols);
    }

    private static float[] Smooth1D(float[] a, int r)
    {
        var n = a.Length; var o = new float[n];
        for (var i = 0; i < n; i++)
        {
            float s = 0; var c = 0;
            for (var k = Math.Max(0, i - r); k <= Math.Min(n - 1, i + r); k++) { s += a[k]; c++; }
            o[i] = s / c;
        }
        return o;
    }

    private static (float med, float mad) MedianMad(float[] a)
    {
        // 샘플링(최대 ~500k)으로 충분
        var step = Math.Max(1, a.Length / 500_000);
        var s = new List<float>(a.Length / step + 1);
        for (var i = 0; i < a.Length; i += step) s.Add(a[i]);
        s.Sort();
        var med = s[s.Count / 2];
        for (var i = 0; i < s.Count; i++) s[i] = Math.Abs(s[i] - med);
        s.Sort();
        return (med, s[s.Count / 2]);
    }

    /// <summary>분리 가능한 박스 블러를 passes 회 적용(가우시안 근사). 경계는 반사(reflect)해서 기울기가 있는 배경에서도 치우치지 않는다.</summary>
    public static float[] Blur(float[] src, int w, int h, int r, int passes)
    {
        if (r <= 0) return (float[])src.Clone();
        var a = (float[])src.Clone(); var tmp = new float[src.Length];
        var line = new float[Math.Max(w, h) + 2 * r];
        for (var p = 0; p < passes; p++)
        {
            for (var y = 0; y < h; y++) BlurLine(a, y * w, 1, w, tmp, y * w, 1, r, line);          // 가로
            for (var x = 0; x < w; x++) BlurLine(tmp, x, w, h, a, x, w, r, line);                 // 세로
        }
        return a;
    }

    private static int Reflect(int i, int n) { if (n == 1) return 0; while (i < 0 || i >= n) i = i < 0 ? -i - 1 : 2 * n - i - 1; return i; }

    private static void BlurLine(float[] src, int so, int sStep, int n, float[] dst, int dOff, int dStep, int r, float[] line)
    {
        var win = 2 * r + 1;
        for (var i = 0; i < n + 2 * r; i++) line[i] = src[so + Reflect(i - r, n) * sStep];
        float s = 0;
        for (var i = 0; i < win; i++) s += line[i];
        for (var i = 0; i < n; i++)
        {
            dst[dOff + i * dStep] = s / win;
            if (i + win < n + 2 * r) s += line[i + win] - line[i];
        }
    }

    private static float[] Median3x3(float[] src, int w, int h)
    {
        var o = new float[src.Length]; var win = new float[9];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var n = 0;
                for (var dy = -1; dy <= 1; dy++)
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        var yy = Reflect(y + dy, h); var xx = Reflect(x + dx, w);
                        win[n++] = src[yy * w + xx];
                    }
                Array.Sort(win, 0, n);
                o[y * w + x] = win[n / 2];
            }
        return o;
    }

    /// <summary>block×block 평균으로 축소한 float BGR 평면(interleaved). 가장자리 부분 블록은 유효 픽셀 평균.</summary>
    private static (float[] data, int sw, int sh) Downscale(RgbBuffer img, int block)
    {
        var sw = (img.Width + block - 1) / block; var sh = (img.Height + block - 1) / block;
        var acc = new float[sw * sh * 3]; var cnt = new int[sw * sh];
        var d = img.Data; var w = img.Width;
        var height = img.Height;
        Parallel.For(0, sh, sy =>
        {
            var yEnd = Math.Min(height, (sy + 1) * block);
            for (var y = sy * block; y < yEnd; y++)
                for (var x = 0; x < w; x++)
                {
                    var si = sy * sw + x / block; var o = (y * w + x) * 3;
                    acc[si * 3] += d[o]; acc[si * 3 + 1] += d[o + 1]; acc[si * 3 + 2] += d[o + 2]; cnt[si]++;
                }
        });
        for (var i = 0; i < cnt.Length; i++)
        {
            var c = Math.Max(1, cnt[i]);
            acc[i * 3] /= c; acc[i * 3 + 1] /= c; acc[i * 3 + 2] /= c;
        }
        return (acc, sw, sh);
    }

    private static float[] ExtractPlane(float[] inter, int w, int h, int c)
    {
        var p = new float[w * h];
        for (var i = 0; i < p.Length; i++) p[i] = inter[i * 3 + c];
        return p;
    }

    private static void InsertPlane(float[] inter, int w, int h, int c, float[] plane)
    {
        for (var i = 0; i < plane.Length; i++) inter[i * 3 + c] = plane[i];
    }

    /// <summary>축소 이미지(블록 중심 기준)를 원 크기로 bilinear 보간. 가장자리 블록 중심 바깥은 선형 외삽.</summary>
    /// <summary>보간 인덱스 쌍과 가중치. 범위 밖이면 가장자리 두 점으로 외삽한다(가중치가 0~1 을 벗어남).</summary>
    private static (int i0, int i1, float t) Lerp(float f, int n)
    {
        if (n < 2) return (0, 0, 0);
        var i0 = (int)Math.Floor(f);
        if (i0 < 0) return (0, 1, f);
        if (i0 >= n - 1) return (n - 2, n - 1, f - (n - 2));
        return (i0, i0 + 1, f - i0);
    }

    private static RgbBuffer UpscaleBilinear(float[] small, int sw, int sh, int w, int h, int block)
    {
        var dst = new byte[w * h * 3];
        // x 방향 보간 위치는 모든 행에서 같으므로 한 번만 구한다(계산식은 그대로라 결과가 같다).
        var xi0 = new int[w]; var xi1 = new int[w]; var xw = new float[w];
        for (var x = 0; x < w; x++)
        {
            var (x0, x1, wx) = Lerp((x + 0.5f) / block - 0.5f, sw);
            xi0[x] = x0 * 3; xi1[x] = x1 * 3; xw[x] = wx;
        }
        Parallel.For(0, h, y =>
        {
            var (y0, y1, wy) = Lerp((y + 0.5f) / block - 0.5f, sh);
            var r0 = y0 * sw * 3; var r1 = y1 * sw * 3; var o = y * w * 3;
            for (var x = 0; x < w; x++, o += 3)
            {
                var wx = xw[x]; var a0 = r0 + xi0[x]; var a1 = r0 + xi1[x]; var b0 = r1 + xi0[x]; var b1 = r1 + xi1[x];
                for (var c = 0; c < 3; c++)
                {
                    var p00 = small[a0 + c]; var p01 = small[a1 + c];
                    var p10 = small[b0 + c]; var p11 = small[b1 + c];
                    var v = (p00 * (1 - wx) + p01 * wx) * (1 - wy) + (p10 * (1 - wx) + p11 * wx) * wy;
                    dst[o + c] = (byte)Math.Clamp(v + 0.5f, 0, 255);
                }
            }
        });
        return new RgbBuffer { Data = dst, Width = w, Height = h };
    }
}
