using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CellCounting.Models;
using CellCounting.Services;
using CellCounting.ViewModels;
using Xunit;

namespace CellCounting.Tests;

public class GalleryTests
{
    private static readonly List<LabelClass> Classes = LabelClass.DefaultTrypanBlue();

    [Fact]
    public void ClassBinSet_TracksAddRemove_AndClassIdChanges()
    {
        var boxes = new ObservableCollection<BoxAnnotation>
        {
            new() { ClassId = 0 }, new() { ClassId = 0 }, new() { ClassId = 1 },
        };
        using var set = new ClassBinSet(Classes, boxes);
        var live = set.Bins.Single(b => b.Class.Name == "live"); var dead = set.Bins.Single(b => b.Class.Name == "dead");
        Assert.Equal(2, live.Count); Assert.Equal(1, dead.Count);

        boxes[0].ClassId = 1;                       // 복사본이 아니므로 속성 변경만으로 즉시 이동
        Assert.Equal(1, live.Count); Assert.Equal(2, dead.Count);
        Assert.DoesNotContain(boxes[0], live.Items);
        Assert.Contains(boxes[0], dead.Items);

        boxes.Add(new BoxAnnotation { ClassId = 3 });
        Assert.Equal(1, set.Bins.Single(b => b.Class.Name == "debris").Count);

        var removed = boxes[1]; boxes.RemoveAt(1);
        Assert.DoesNotContain(removed, live.Items);
        Assert.Equal(0, live.Count);
        removed.ClassId = 1;                        // 제거된 박스는 더 이상 추적하지 않는다
        Assert.Equal(2, dead.Count);

        boxes.Clear();                              // Reset
        Assert.All(set.Bins, b => Assert.Equal(0, b.Count));
    }

    [Fact]
    public void ClassBinSet_Dispose_StopsTracking()
    {
        var boxes = new ObservableCollection<BoxAnnotation> { new() { ClassId = 0 } };
        var set = new ClassBinSet(Classes, boxes);
        var live = set.Bins.Single(b => b.Class.Name == "live");
        set.Dispose();
        boxes.Add(new BoxAnnotation { ClassId = 0 });
        Assert.Equal(0, live.Count);
    }

    [Fact]
    public void BoxThumbnailer_MakesSmallIndependentBitmap_UsingViewOffset()
    {
        var src = new WriteableBitmap(200, 100, 96, 96, PixelFormats.Bgr24, null);
        var px = new byte[200 * 100 * 3];
        for (var i = 0; i < px.Length; i += 3) { px[i] = 10; px[i + 1] = 20; px[i + 2] = 30; }
        src.WritePixels(new Int32Rect(0, 0, 200, 100), px, 200 * 3, 0); src.Freeze();

        var box = new BoxAnnotation { X = 60, Y = 50, Width = 40, Height = 20 };   // 원본 좌표
        var t = BoxThumbnailer.Make(src, new Point(10, 10), box, size: 48, margin: 0.25);

        Assert.NotNull(t);
        Assert.True(t!.IsFrozen);
        Assert.Equal(PixelFormats.Bgra32, t.Format);
        Assert.Equal(48, Math.Max(t.PixelWidth, t.PixelHeight));
        Assert.True(t.PixelWidth > t.PixelHeight, "가로로 긴 박스는 가로가 48");
        Assert.IsNotType<CroppedBitmap>(t); Assert.IsNotType<TransformedBitmap>(t);   // 원본을 참조하지 않는 복사본

        var outside = new BoxAnnotation { X = 500, Y = 500, Width = 10, Height = 10 };
        Assert.Null(BoxThumbnailer.Make(src, new Point(0, 0), outside));
    }

    /// <summary>불투명한 픽셀이 차지하는 영역(x, y, w, h).</summary>
    private static (int X, int Y, int W, int H) Opaque(BitmapSource b)
    {
        var px = new byte[b.PixelWidth * b.PixelHeight * 4]; b.CopyPixels(px, b.PixelWidth * 4, 0);
        int x1 = int.MaxValue, y1 = int.MaxValue, x2 = -1, y2 = -1;
        for (var y = 0; y < b.PixelHeight; y++)
            for (var x = 0; x < b.PixelWidth; x++)
                if (px[(y * b.PixelWidth + x) * 4 + 3] != 0) { x1 = Math.Min(x1, x); y1 = Math.Min(y1, y); x2 = Math.Max(x2, x); y2 = Math.Max(y2, y); }
        return (x1, y1, x2 - x1 + 1, y2 - y1 + 1);
    }

    [Fact]
    public void GalleryThumbnail_SameScale_UsesOneCanvasSize_AndShrinksOnlyOversized()
    {
        var src = new WriteableBitmap(200, 200, 96, 96, PixelFormats.Bgr24, null); src.Freeze();
        (BitmapSource? Image, bool Shrunk) Make(double x, double y, double w, double h, int window)
            => BoxThumbnailer.MakeForGallery(src, new Point(10, 10), new BoxAnnotation { X = x, Y = y, Width = w, Height = h }, window);

        var small = Make(100, 100, 8, 8, 40); var cell = Make(100, 100, 20, 20, 40);
        Assert.Equal((40, 40), (small.Image!.PixelWidth, small.Image.PixelHeight));
        Assert.Equal((40, 40), (cell.Image!.PixelWidth, cell.Image.PixelHeight));
        Assert.Equal((14, 14, 12, 12), Opaque(small.Image));     // 8px + 여백 25%씩, 칸 가운데
        Assert.Equal((5, 5, 30, 30), Opaque(cell.Image));
        Assert.False(small.Shrunk); Assert.False(cell.Shrunk);

        var tight = Make(100, 100, 36, 36, 40);                  // 여백만 줄이고 배율은 유지
        Assert.Equal(40, tight.Image!.PixelWidth); Assert.False(tight.Shrunk);
        var big = Make(60, 60, 80, 50, 40);
        Assert.Equal(80, big.Image!.PixelWidth); Assert.True(big.Shrunk);

        var edge = Make(10, 10, 20, 20, 40);                     // 이미지 모서리: 잘린 쪽은 투명, 세포는 그대로 가운데
        Assert.Equal((10, 10, 25, 25), Opaque(edge.Image!));
        var fit = Make(100, 100, 8, 4, 0);
        Assert.Equal((12, 6), (fit.Image!.PixelWidth, fit.Image.PixelHeight)); Assert.False(fit.Shrunk);
        Assert.Null(Make(500, 500, 10, 10, 40).Image);
    }

    [Fact]
    public void ChangeClass_AndUndo_RoundTrip_AndConfirmsPredicted()
    {
        var main = new MainViewModel();
        var vm = main.Labeling;
        var a = new BoxAnnotation { ClassId = 0, ColorHex = "#2ECC71", IsPredicted = true };
        var b = new BoxAnnotation { ClassId = 1, ColorHex = "#E74C3C" };
        var dead = vm.Classes.Single(c => c.Name == "dead");

        Assert.False(vm.UndoCommand.CanExecute(null));
        vm.ChangeClassCommand.Execute(new BoxDropArgs([a, b], dead));

        Assert.Equal(1, a.ClassId); Assert.Equal(dead.ColorHex, a.ColorHex); Assert.False(a.IsPredicted);
        Assert.Equal(1, b.ClassId);                                              // 이미 dead: 변경 없음
        Assert.True(vm.UndoCommand.CanExecute(null));
        Assert.True(main.IsDirty);

        vm.UndoCommand.Execute(null);
        Assert.Equal(0, a.ClassId); Assert.Equal("#2ECC71", a.ColorHex); Assert.True(a.IsPredicted);
        Assert.False(vm.UndoCommand.CanExecute(null));
    }
}
