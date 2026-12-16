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

    /// <summary>같은 배율 보기에서 썸네일 한 칸이 담는 범위 = 대표 세포 크기 × 이 값.</summary>
    public const double WindowPerCell = 2.0;

    /// <summary>
    /// 라벨링 갤러리용 썸네일. 확대하지 않은 원본 픽셀 그대로 만들고 확대는 화면(Image.Stretch)이 하므로, 칸 크기를 바꿔도 다시 만들 필요가 없다.
    /// windowPx = 0 이면 박스+여백만 잘라 칸에 꽉 차게 보인다(칸에 맞춤).
    /// windowPx > 0 이면 그 크기의 투명한 정사각형 가운데에 놓아 모든 썸네일이 같은 배율로 보인다.
    /// 박스가 windowPx 보다 크면 칸에 들어가도록 줄여 보이고 Shrunk = true 를 돌려준다.
    /// </summary>
    public static (BitmapSource? Image, bool Shrunk) MakeForGallery(BitmapSource source, Point viewOffset, BoxAnnotation box, int windowPx, double margin = DefaultMargin)
    {
        // 여백을 포함한 박스를 정수 픽셀로. 같은 배율이면 여백 때문에 칸을 넘지 않도록 여백부터 줄인다.
        var longSide = (int)Math.Ceiling(Math.Max(box.Width, box.Height));
        var shrunk = windowPx > 0 && longSide > windowPx;
        var limit = windowPx > 0 ? Math.Max(windowPx, longSide) : int.MaxValue;
        var cw = Math.Max(1, (int)Math.Min(limit, Math.Ceiling(box.Width * (1 + 2 * margin))));
        var ch = Math.Max(1, (int)Math.Min(limit, Math.Ceiling(box.Height * (1 + 2 * margin))));
        var left = (int)Math.Round(box.CenterX - viewOffset.X - cw / 2.0);
        var top = (int)Math.Round(box.CenterY - viewOffset.Y - ch / 2.0);

        // 표시 이미지 밖으로 나간 부분은 투명하게 남긴다(세포가 칸 가운데에 있도록)
        int x0 = Math.Max(0, left), y0 = Math.Max(0, top);
        int x1 = Math.Min(source.PixelWidth, left + cw), y1 = Math.Min(source.PixelHeight, top + ch);
        if (x1 <= x0 || y1 <= y0) return (null, false);

        int tw = windowPx > 0 ? limit : cw, th = windowPx > 0 ? limit : ch;
        var stride = tw * 4;
        var px = new byte[stride * th];   // 0 = 투명
        var conv = new FormatConvertedBitmap(new CroppedBitmap(source, new Int32Rect(x0, y0, x1 - x0, y1 - y0)), PixelFormats.Bgra32, null, 0);
        var ox = (tw - cw) / 2 + (x0 - left); var oy = (th - ch) / 2 + (y0 - top);
        conv.CopyPixels(px, stride, oy * stride + ox * 4);

        var result = BitmapSource.Create(tw, th, 96, 96, PixelFormats.Bgra32, null, px, stride);
        result.Freeze();
        return (result, shrunk);
    }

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
