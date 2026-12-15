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
        dst[..(plane * 3)].Fill(padValue);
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
