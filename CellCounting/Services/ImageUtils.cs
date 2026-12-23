using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CellCounting.Services;

/// <summary>WPF 이미징 API 기반 로딩/픽셀 추출. 외부 이미지 라이브러리 의존 없음.</summary>
public static class ImageUtils
{
    /// <summary>파일 잠금 없이 전체를 메모리에 올린 BitmapImage.</summary>
    public static BitmapImage LoadBitmap(string path)
    {
        var bmp = new BitmapImage();
        using var fs = File.OpenRead(path);
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = fs;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    public static (int Width, int Height) ReadSize(string path)
    {
        using var fs = File.OpenRead(path);
        var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var f = dec.Frames[0];
        return (f.PixelWidth, f.PixelHeight);
    }

    /// <summary>BGR24 픽셀 버퍼. stride = width*3.</summary>
    public sealed class RgbBuffer
    {
        public required byte[] Data { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public int Stride => Width * 3;
    }

    public static RgbBuffer ToBgr24(BitmapSource src)
    {
        BitmapSource s = src.Format == PixelFormats.Bgr24 ? src : new FormatConvertedBitmap(src, PixelFormats.Bgr24, null, 0);
        var w = s.PixelWidth; var h = s.PixelHeight;
        var data = new byte[w * h * 3];
        s.CopyPixels(data, w * 3, 0);
        return new RgbBuffer { Data = data, Width = w, Height = h };
    }

    /// <summary>
    /// 소스 영역(sx,sy,sw,sh)을 dstW×dstH 로 bilinear 리사이즈해 CHW float(0~1, RGB) 텐서 영역에 기록한다.
    /// 범위 밖은 padValue 로 채운다(레터박스 패딩).
    /// </summary>
    public static void ResizeRegionToTensor(RgbBuffer src, int sx, int sy, int sw, int sh,
        float[] dst, int tensorW, int tensorH, int dstX, int dstY, int dstW, int dstH, float padValue = 114f / 255f)
        => ResizeRegionToTensor(src, sx, sy, sw, sh, dst.AsSpan(), tensorW, tensorH, dstX, dstY, dstW, dstH, padValue);

    /// <summary>Span 버전: 큰 배치 버퍼의 일부 구간에 바로 쓴다.</summary>
    public static void ResizeRegionToTensor(RgbBuffer src, int sx, int sy, int sw, int sh,
        Span<float> dst, int tensorW, int tensorH, int dstX, int dstY, int dstW, int dstH, float padValue = 114f / 255f)
    {
        var plane = tensorW * tensorH;
        var covers = dstX <= 0 && dstY <= 0 && dstX + dstW >= tensorW && dstY + dstH >= tensorH;
        if (!covers) dst[..(plane * 3)].Fill(padValue);   // 영역이 텐서를 다 덮으면 패딩이 남지 않는다
        if (sw == dstW && sh == dstH) { CopyRegionToTensor(src, sx, sy, dst, tensorW, tensorH, dstX, dstY, dstW, dstH); return; }
        var scaleX = (double)sw / dstW; var scaleY = (double)sh / dstH;
        for (var y = 0; y < dstH; y++)
        {
            var fy = (y + 0.5) * scaleY - 0.5 + sy;
            var y0 = (int)Math.Floor(fy); var wy = (float)(fy - y0);
            var y1 = Math.Clamp(y0 + 1, 0, src.Height - 1); y0 = Math.Clamp(y0, 0, src.Height - 1);
            var ty = dstY + y;
            if (ty < 0 || ty >= tensorH) continue;
            for (var x = 0; x < dstW; x++)
            {
                var fx = (x + 0.5) * scaleX - 0.5 + sx;
                var x0 = (int)Math.Floor(fx); var wx = (float)(fx - x0);
                var x1 = Math.Clamp(x0 + 1, 0, src.Width - 1); x0 = Math.Clamp(x0, 0, src.Width - 1);
                var tx = dstX + x;
                if (tx < 0 || tx >= tensorW) continue;
                var o = ty * tensorW + tx;
                for (var c = 0; c < 3; c++)
                {
                    // BGR 버퍼에서 RGB 순서로 읽는다
                    var sc = 2 - c;
                    float p00 = src.Data[(y0 * src.Width + x0) * 3 + sc], p01 = src.Data[(y0 * src.Width + x1) * 3 + sc];
                    float p10 = src.Data[(y1 * src.Width + x0) * 3 + sc], p11 = src.Data[(y1 * src.Width + x1) * 3 + sc];
                    var v = (p00 * (1 - wx) + p01 * wx) * (1 - wy) + (p10 * (1 - wx) + p11 * wx) * wy;
                    dst[c * plane + o] = v / 255f;
                }
            }
        }
    }

    private static readonly float[] ByteToUnit = Enumerable.Range(0, 256).Select(i => i / 255f).ToArray();

    /// <summary>
    /// 크기 변환이 없을 때(타일이 이미 모델 입력 크기)의 빠른 경로. 보간 가중치가 전부 0 이라
    /// 일반 경로와 비트 단위로 같은 값이 나온다. 픽셀마다 보간식을 계산하지 않고 그대로 옮긴다.
    /// </summary>
    private static void CopyRegionToTensor(RgbBuffer src, int sx, int sy, Span<float> dst, int tensorW, int tensorH, int dstX, int dstY, int dstW, int dstH)
    {
        var plane = tensorW * tensorH;
        var lut = ByteToUnit; var data = src.Data; var w = src.Width;
        var xStart = Math.Max(0, -dstX); var xEnd = Math.Min(dstW, tensorW - dstX);
        var n = xEnd - xStart;
        if (n <= 0) return;
        var inside = sx + xStart >= 0 && sx + xEnd <= w;   // 소스 x 를 가장자리로 당길 필요가 없는가
        for (var y = 0; y < dstH; y++)
        {
            var ty = dstY + y;
            if (ty < 0 || ty >= tensorH) continue;
            var rowBase = Math.Clamp(sy + y, 0, src.Height - 1) * w;
            var o = ty * tensorW + dstX + xStart;
            var r = dst.Slice(o, n); var g = dst.Slice(plane + o, n); var b = dst.Slice(2 * plane + o, n);
            if (inside)
            {
                var row = data.AsSpan((rowBase + sx + xStart) * 3, n * 3);
                for (var i = 0; i < n; i++)
                {
                    b[i] = lut[row[i * 3]]; g[i] = lut[row[i * 3 + 1]]; r[i] = lut[row[i * 3 + 2]];   // BGR → RGB
                }
            }
            else
            {
                for (var i = 0; i < n; i++)
                {
                    var so = (rowBase + Math.Clamp(sx + xStart + i, 0, w - 1)) * 3;
                    b[i] = lut[data[so]]; g[i] = lut[data[so + 1]]; r[i] = lut[data[so + 2]];
                }
            }
        }
    }

    /// <summary>BGR24 버퍼 → 고정(Frozen) BitmapSource. 96 DPI.</summary>
    public static BitmapSource FromBgr24(RgbBuffer buf)
    {
        var bmp = BitmapSource.Create(buf.Width, buf.Height, 96, 96, PixelFormats.Bgr24, null, buf.Data, buf.Stride);
        bmp.Freeze();
        return bmp;
    }

    public static void SavePng(RgbBuffer buf, string path)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(FromBgr24(buf)));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    /// <summary>영역을 잘라 새 버퍼를 만든다. 영역은 이미지 안으로 클램프된다.</summary>
    /// <summary>
    /// BGR24 버퍼를 압축 없는 24비트 BMP 로 저장한다(카메라 촬영본: 화질 손실이 없다).
    /// 버퍼가 이미 BMP 의 픽셀 순서(BGR)라서 인코더를 거치지 않고 머리말과 줄만 쓴다(줄은 아래에서 위로, 4바이트 단위로 채움).
    /// </summary>
    public static void SaveBmp(RgbBuffer buf, string path)
    {
        int w = buf.Width, h = buf.Height, stride = w * 3, padded = (stride + 3) & ~3, size = padded * h;
        Span<byte> head = stackalloc byte[54];
        head.Clear();
        head[0] = (byte)'B'; head[1] = (byte)'M';
        BitConverter.TryWriteBytes(head[2..], 54 + size);
        BitConverter.TryWriteBytes(head[10..], 54);
        BitConverter.TryWriteBytes(head[14..], 40);
        BitConverter.TryWriteBytes(head[18..], w);
        BitConverter.TryWriteBytes(head[22..], h);
        BitConverter.TryWriteBytes(head[26..], (short)1);
        BitConverter.TryWriteBytes(head[28..], (short)24);
        BitConverter.TryWriteBytes(head[34..], size);
        BitConverter.TryWriteBytes(head[38..], 3780);   // 96 DPI
        BitConverter.TryWriteBytes(head[42..], 3780);
        Span<byte> pad = stackalloc byte[3];
        pad.Clear(); pad = pad[..(padded - stride)];
        // 파일 크기만 한 임시 배열을 만들지 않고 줄 단위로 흘려 쓴다(주기 촬영에서 메모리를 아낀다)
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        fs.Write(head);
        for (var y = h - 1; y >= 0; y--)
        {
            fs.Write(buf.Data, y * stride, stride);
            if (pad.Length > 0) fs.Write(pad);
        }
    }

    /// <summary>
    /// 이미지 파일을 BGR24 버퍼로 읽는다. <see cref="SaveBmp"/> 로 쓴 것과 같은 꼴(압축 없는 24비트 BMP)이면
    /// 디코더를 거치지 않고 빌린 버퍼(<see cref="FrameBuffers"/>)에 바로 읽고, 그 밖의 형식은 일반 경로로 읽는다.
    /// </summary>
    public static RgbBuffer LoadBgr24(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            Span<byte> head = stackalloc byte[54];
            if (fs.Read(head) == 54 && head[0] == 'B' && head[1] == 'M')
            {
                var offset = BitConverter.ToInt32(head[10..]); var info = BitConverter.ToInt32(head[14..]);
                var w = BitConverter.ToInt32(head[18..]); var h = BitConverter.ToInt32(head[22..]);
                var bpp = BitConverter.ToInt16(head[28..]); var compression = BitConverter.ToInt32(head[30..]);
                if (info >= 40 && bpp == 24 && compression == 0 && w > 0 && h > 0 && offset >= 54)
                {
                    int stride = w * 3, padded = (stride + 3) & ~3;
                    if (fs.Length >= offset + (long)padded * h)
                    {
                        var data = FrameBuffers.Rent(stride * h);
                        Span<byte> skip = stackalloc byte[3];
                        fs.Position = offset;
                        for (var y = h - 1; y >= 0; y--)
                        {
                            fs.ReadExactly(data, y * stride, stride);
                            if (padded > stride) fs.ReadExactly(skip[..(padded - stride)]);
                        }
                        return new RgbBuffer { Data = data, Width = w, Height = h };
                    }
                }
            }
        }
        catch (EndOfStreamException) { /* 잘린 파일 → 일반 경로가 오류를 알린다 */ }
        return ToBgr24(LoadBitmap(path));
    }

    public static RgbBuffer Crop(RgbBuffer src, int x, int y, int w, int h)
    {
        var r = ClampRect(x, y, w, h, src.Width, src.Height);
        if (r.X == 0 && r.Y == 0 && r.Width == src.Width && r.Height == src.Height) return src;
        var data = new byte[r.Width * r.Height * 3];
        for (var row = 0; row < r.Height; row++)
            Buffer.BlockCopy(src.Data, ((r.Y + row) * src.Width + r.X) * 3, data, row * r.Width * 3, r.Width * 3);
        return new RgbBuffer { Data = data, Width = r.Width, Height = r.Height };
    }

    public static Int32Rect ClampRect(int x, int y, int w, int h, int maxW, int maxH)
    {
        x = Math.Clamp(x, 0, Math.Max(0, maxW - 1)); y = Math.Clamp(y, 0, Math.Max(0, maxH - 1));
        w = Math.Clamp(w, 1, maxW - x); h = Math.Clamp(h, 1, maxH - y);
        return new Int32Rect(x, y, w, h);
    }
}
