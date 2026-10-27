using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CellCounting.Models;

namespace CellCounting.Services;

/// <summary>
/// 박스 하나를 잘라 작은 독립 비트맵(썸네일)으로 만든다. 갤러리 스트립(시안 A)과 정렬 보드(시안 B)가 공유한다.
/// 결과는 원본 비트맵을 참조하지 않는 복사본이라, 원본을 버려도 썸네일만 남길 수 있다(메모리 누수 방지).
/// </summary>
public static class BoxThumbnailer
{
    public const int DefaultSize = 48;
    public const double DefaultMargin = 0.25;

    /// <summary>
    /// <paramref name="source"/> 는 화면에 보이는 이미지(ROI 크롭·보정본일 수 있음), <paramref name="viewOffset"/> 는 그 원점의 원본 좌표.
    /// 박스는 원본 좌표다. 박스가 표시 영역 밖이면 null.
    /// </summary>
    public static BitmapSource? Make(BitmapSource source, Point viewOffset, BoxAnnotation box, int size = DefaultSize, double margin = DefaultMargin)
    {
        var mw = box.Width * margin; var mh = box.Height * margin;
        var x0 = box.X - mw - viewOffset.X; var y0 = box.Y - mh - viewOffset.Y;
        var x1 = box.X + box.Width + mw - viewOffset.X; var y1 = box.Y + box.Height + mh - viewOffset.Y;
        if (x1 <= 0 || y1 <= 0 || x0 >= source.PixelWidth || y0 >= source.PixelHeight) return null;

        var r = ImageUtils.ClampRect((int)Math.Floor(x0), (int)Math.Floor(y0),
            (int)Math.Ceiling(x1 - Math.Floor(x0)), (int)Math.Ceiling(y1 - Math.Floor(y0)), source.PixelWidth, source.PixelHeight);
        if (r.Width < 1 || r.Height < 1) return null;

        BitmapSource bmp = new CroppedBitmap(source, r);
        var scale = (double)size / Math.Max(r.Width, r.Height);
        if (Math.Abs(scale - 1) > 1e-6) bmp = new TransformedBitmap(bmp, new ScaleTransform(scale, scale));
        var conv = bmp.Format == PixelFormats.Bgra32 ? bmp : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);

        var tw = Math.Max(1, conv.PixelWidth); var th = Math.Max(1, conv.PixelHeight);
        var stride = tw * 4;
        var px = new byte[stride * th];
        conv.CopyPixels(px, stride, 0);
        var result = BitmapSource.Create(tw, th, 96, 96, PixelFormats.Bgra32, null, px, stride);
        result.Freeze();
        return result;
    }
}
