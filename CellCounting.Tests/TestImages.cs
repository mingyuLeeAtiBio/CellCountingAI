using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CellCounting.Tests;

internal static class TestImages
{
    /// <summary>단색 PNG 를 만든다. color 는 (R,G,B).</summary>
    public static string WriteSolidPng(string path, int w, int h, (byte R, byte G, byte B) color)
    {
        var wb = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr24, null);
        var stride = w * 3;
        var px = new byte[stride * h];
        for (var i = 0; i < px.Length; i += 3) { px[i] = color.B; px[i + 1] = color.G; px[i + 2] = color.R; }
        wb.WritePixels(new System.Windows.Int32Rect(0, 0, w, h), px, stride, 0);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(wb));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = File.Create(path);
        enc.Save(fs);
        return path;
    }

    public static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "CellCountingTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }
}
