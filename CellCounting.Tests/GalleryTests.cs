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
