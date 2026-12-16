using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using CellCounting.Controls;
using CellCounting.Models;
using CellCounting.Services;
using CellCounting.ViewModels;
using CellCounting.Views;
using Xunit;
using Path = System.IO.Path;

namespace CellCounting.Tests;

/// <summary>실제 라벨링 화면(화면 밖 창)에서 자동 확대, 캔버스 키 판정, 입력칸 보호, 선택 표시를 확인한다.</summary>
public class LabelingViewTests
{
    private static void RunSta(Action body)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try { body(); } catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();
        if (error != null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    private static void Pump(Func<bool> until)
    {
        var end = DateTime.UtcNow.AddSeconds(10);
        do
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            if (until()) return;
            Thread.Sleep(10);
        } while (DateTime.UtcNow < end);
        throw new TimeoutException();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) yield return t;
            foreach (var d in Descendants<T>(c)) yield return d;
        }
    }

    /// <summary>키 누름을 대상 요소에 보낸다. 반환값은 단축키나 판정 키로 소비됐는지(true 면 글자가 입력되지 않는다).</summary>
    private static bool Press(UIElement target, Key key)
    {
        var src = PresentationSource.FromVisual(target)!;
        var pre = new KeyEventArgs(Keyboard.PrimaryDevice, src, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        target.RaiseEvent(pre);
        if (pre.Handled) return true;
        var down = new KeyEventArgs(Keyboard.PrimaryDevice, src, 0, key) { RoutedEvent = Keyboard.KeyDownEvent };
        target.RaiseEvent(down);
        return down.Handled;
    }

    private static MainViewModel MakeProject()
    {
        var dir = TestImages.TempDir();
        var p = new LabelProject(); p.Preprocess.Enabled = false;
        foreach (var n in new[] { "a.png", "b.png" })
        {
            var item = new ImageItem { Path = TestImages.WriteSolidPng(Path.Combine(dir, n), 1000, 800, (120, 120, 120)), Width = 1000, Height = 800 };
            foreach (var (x, y) in new[] { (300, 300), (600, 300), (450, 500) })
                item.Boxes.Add(new BoxAnnotation { X = x, Y = y, Width = 20, Height = 20, ClassId = BoxAnnotation.Unlabeled, IsPredicted = true, ColorHex = BoxAnnotation.UnlabeledColor });
            p.Images.Add(item);
        }
        var file = Path.Combine(dir, "project.json"); ProjectStore.Save(p, file);
        var main = new MainViewModel(); main.OpenProjectFrom(file);
        return main;
    }

    [Fact]
    public void Canvas_FollowsSelection_JudgesByKey_AndLeavesTextBoxesAlone() => RunSta(() =>
    {
        var app = new App(); app.InitializeComponent();
        var main = MakeProject(); var vm = main.Labeling;
        var view = new LabelingView { DataContext = vm };
        var win = new Window { Content = view, Width = 1400, Height = 860, Left = -5000, Top = -5000, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
        win.Show();
        try
        {
            var canvas = Descendants<AnnotationCanvas>(view).Single();
            var scroller = Descendants<ScrollViewer>(canvas).First();
            Pump(() => !vm.IsBusy && vm.CurrentBitmap != null && canvas.ActualHeight > 0);
            var fit = vm.Zoom;
            void AssertCentered(BoxAnnotation b)
            {
                Assert.InRange(b.CenterX * vm.Zoom - scroller.HorizontalOffset, scroller.ViewportWidth / 2 - 3, scroller.ViewportWidth / 2 + 3);
                Assert.InRange(b.CenterY * vm.Zoom - scroller.VerticalOffset, scroller.ViewportHeight / 2 - 3, scroller.ViewportHeight / 2 + 3);
            }

            // 1) 선택하면 확대되어 가운데로
            vm.SelectedBox = vm.GalleryItems[0]; Pump(() => vm.Zoom > fit * 2); AssertCentered(vm.SelectedBox);

            // 선택 표시: 칠 없음, 실선. 선택하지 않은 미확정 박스는 점선
            var rects = Descendants<Rectangle>(canvas).Where(r => r.DataContext is BoxAnnotation).ToList();
            var sel = rects.Single(r => r.DataContext == vm.SelectedBox);
            Assert.Null(sel.Fill); Assert.True(sel.StrokeDashArray is null or { Count: 0 });
            Assert.All(rects.Where(r => r != sel), r => Assert.Equal(2, r.StrokeDashArray.Count));

            // 2) 캔버스에서 숫자키 → 판정 후 다음으로. 사용자가 맞춘 배율은 유지
            vm.Zoom = 7;
            var first = vm.SelectedBox;
            Assert.True(Press(canvas, Key.D2));
            Assert.Equal(1, first.ClassId); Assert.Same(vm.GalleryItems[1], vm.SelectedBox);
            Pump(() => true); Assert.Equal(7, vm.Zoom); AssertCentered(vm.SelectedBox!);
            Assert.True(Press(canvas, Key.Tab)); Assert.Same(vm.GalleryItems[2], vm.SelectedBox);

            // 다음 프레임으로 넘어가도 첫 세포를 같은 배율로 따라간다
            Press(canvas, Key.Tab); Assert.Same(vm.Images[1], vm.CurrentImage);
            Pump(() => !vm.IsBusy && vm.Zoom == 7); AssertCentered(vm.SelectedBox!);

            // 3) F: 전체 보기 ↔ 확대
            Assert.True(Press(canvas, Key.F)); Pump(() => true); Assert.True(vm.IsOverview); Assert.Equal(fit, vm.Zoom, 1);
            Press(canvas, Key.D1); Pump(() => true); Assert.Equal(fit, vm.Zoom, 1);     // 전체 보기에서는 판정해도 확대하지 않는다
            Press(canvas, Key.F); Pump(() => vm.Zoom == 7); AssertCentered(vm.SelectedBox!);

            // 선택이 없으면 숫자키는 그릴 클래스만 고른다
            vm.SelectedBox = null; Press(canvas, Key.D3);
            Assert.Null(vm.SelectedBox); Assert.Equal(2, vm.SelectedClass!.Id);

            // 4) 입력칸: 한 글자 단축키가 먹지 않는다. 캔버스로 돌아오면 다시 동작한다
            vm.SelectedBox = vm.GalleryItems[0]; var before = (vm.SelectedBox.ClassId, vm.CurrentImage, vm.IsOverview, vm.CurrentImage!.IsDone);
            var box = Descendants<TextBox>(view).First();
            foreach (var k in new[] { Key.D1, Key.D2, Key.A, Key.C, Key.D, Key.F, Key.P }) Assert.False(Press(box, k), $"{k} 가 단축키로 먹힘");
            Press(box, Key.Space);   // 스페이스는 입력칸이 직접 처리한다. 프레임 완료 표시만 안 되면 된다
            Assert.Equal(before, (vm.SelectedBox.ClassId, vm.CurrentImage, vm.IsOverview, vm.CurrentImage!.IsDone));
            box.Text = "33"; Assert.True(Press(box, Key.Enter)); Assert.Equal(33, vm.Pre.CellDiameterPx);
            Press(canvas, Key.F); Assert.True(vm.IsOverview);

            // 5) 선택한 박스의 변/모서리를 끌어 크기 조절. 되돌리기, 취소, 전체 보기에서는 손잡이 없음
            Press(canvas, Key.F); Pump(() => vm.Zoom == 7);
            var rb = vm.SelectedBox!; var was = new Rect(rb.X, rb.Y, rb.Width, rb.Height); var thumb = rb.Thumbnail; var count = vm.CurrentImage!.Boxes.Count;
            Rect Now() => new(rb.X, rb.Y, rb.Width, rb.Height);
            void Drag(Point a, Point b) { canvas.PointerDown(a); canvas.PointerMove(b); canvas.PointerUp(b); }
            Drag(was.BottomRight, was.BottomRight + new Vector(6, -4));
            Assert.Equal(new Rect(was.X, was.Y, 26, 16), Now()); Assert.NotSame(thumb, rb.Thumbnail);
            Assert.Same(rb, vm.SelectedBox); Assert.Equal(count, vm.CurrentImage.Boxes.Count);
            vm.UndoCommand.Execute(null); Assert.Equal(was, Now());
            Drag(new Point(was.Left, was.Top + 10), new Point(was.Left - 5, was.Top + 13));          // 왼쪽 변: 가로만
            Assert.Equal(new Rect(was.X - 5, was.Y, 25, 20), Now()); vm.UndoCommand.Execute(null);
            Drag(was.TopLeft, was.BottomRight + new Vector(50, 50)); Assert.Equal(new Rect(was.Right - 3, was.Bottom - 3, 3, 3), Now()); vm.UndoCommand.Execute(null);
            canvas.PointerDown(was.TopLeft); canvas.PointerMove(was.TopLeft - new Vector(9, 9)); Press(canvas, Key.Escape);
            Assert.Equal(was, Now()); Assert.Same(rb, vm.SelectedBox);
            Drag(was.TopLeft, was.TopLeft); Assert.Equal(was, Now()); Assert.Same(rb, vm.SelectedBox);   // 움직이지 않은 클릭
            Press(canvas, Key.F); Assert.True(vm.IsOverview); Pump(() => true);
            canvas.PointerDown(was.BottomRight); canvas.PointerMove(was.BottomRight + new Vector(30, 30)); Assert.Equal(was, Now());
            canvas.PointerUp(was.BottomRight);
        }
        finally { win.Close(); }
    });
}
