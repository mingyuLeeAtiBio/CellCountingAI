using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CellCounting.Models;

namespace CellCounting.Controls;

/// <summary>
/// 이미지 위에 바운딩박스를 그리고 선택/삭제하는 라벨링 캔버스.
///  - 드래그: 새 박스 (CurrentClass 로 생성)
///  - 클릭: 박스 선택 (가장 작은 박스 우선)
///  - Delete: 선택 박스 삭제
///  - Ctrl+휠: 확대/축소
/// 모든 좌표는 이미지 픽셀 단위다(LayoutTransform 이 화면 배율을 처리).
/// </summary>
public partial class AnnotationCanvas : UserControl
{
    public static readonly DependencyProperty ImageSourceProperty =
        DependencyProperty.Register(nameof(ImageSource), typeof(BitmapSource), typeof(AnnotationCanvas),
            new PropertyMetadata(null, OnImageChanged));
    public static readonly DependencyProperty BoxesProperty =
        DependencyProperty.Register(nameof(Boxes), typeof(ObservableCollection<BoxAnnotation>), typeof(AnnotationCanvas));
    public static readonly DependencyProperty SelectedBoxProperty =
        DependencyProperty.Register(nameof(SelectedBox), typeof(BoxAnnotation), typeof(AnnotationCanvas),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSelectedChanged));
    public static readonly DependencyProperty CurrentClassProperty =
        DependencyProperty.Register(nameof(CurrentClass), typeof(LabelClass), typeof(AnnotationCanvas));
    public static readonly DependencyProperty ZoomProperty =
        DependencyProperty.Register(nameof(Zoom), typeof(double), typeof(AnnotationCanvas),
            new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnZoomChanged));
    /// <summary>표시 이미지의 원점이 원본 이미지에서 어디인지(ROI 크롭 오프셋). 박스 좌표는 원본 기준.</summary>
    public static readonly DependencyProperty ViewOffsetProperty =
        DependencyProperty.Register(nameof(ViewOffset), typeof(Point), typeof(AnnotationCanvas),
            new PropertyMetadata(new Point(0, 0), OnViewOffsetChanged));
    public static readonly DependencyProperty IsReadOnlyProperty =
        DependencyProperty.Register(nameof(IsReadOnly), typeof(bool), typeof(AnnotationCanvas), new PropertyMetadata(false));
    public static readonly DependencyProperty StrokeThicknessProperty =
        DependencyProperty.Register(nameof(StrokeThickness), typeof(double), typeof(AnnotationCanvas), new PropertyMetadata(1.5));
    public static readonly DependencyProperty SelectedStrokeThicknessProperty =
        DependencyProperty.Register(nameof(SelectedStrokeThickness), typeof(double), typeof(AnnotationCanvas), new PropertyMetadata(3.0));

    public BitmapSource? ImageSource { get => (BitmapSource?)GetValue(ImageSourceProperty); set => SetValue(ImageSourceProperty, value); }
    public ObservableCollection<BoxAnnotation>? Boxes { get => (ObservableCollection<BoxAnnotation>?)GetValue(BoxesProperty); set => SetValue(BoxesProperty, value); }
    public BoxAnnotation? SelectedBox { get => (BoxAnnotation?)GetValue(SelectedBoxProperty); set => SetValue(SelectedBoxProperty, value); }
    public LabelClass? CurrentClass { get => (LabelClass?)GetValue(CurrentClassProperty); set => SetValue(CurrentClassProperty, value); }
    public double Zoom { get => (double)GetValue(ZoomProperty); set => SetValue(ZoomProperty, value); }
    public Point ViewOffset { get => (Point)GetValue(ViewOffsetProperty); set => SetValue(ViewOffsetProperty, value); }
    public bool IsReadOnly { get => (bool)GetValue(IsReadOnlyProperty); set => SetValue(IsReadOnlyProperty, value); }
    public double StrokeThickness { get => (double)GetValue(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }
    public double SelectedStrokeThickness { get => (double)GetValue(SelectedStrokeThicknessProperty); set => SetValue(SelectedStrokeThicknessProperty, value); }

    /// <summary>사용자가 새 박스를 그렸을 때.</summary>
    public event EventHandler<BoxAnnotation>? BoxCreated;

    private Point _dragStart;
    private bool _dragging;
    private const double MinBoxPx = 3;

    public AnnotationCanvas()
    {
        InitializeComponent();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private static void OnImageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var c = (AnnotationCanvas)d;
        if (e.NewValue is BitmapSource b)
        {
            // Stretch=Fill + 픽셀 크기 고정 → 이미지 DPI 와 무관하게 1 unit = 1 pixel
            c.Root.Width = b.PixelWidth; c.Root.Height = b.PixelHeight;
            c.Overlay.Width = b.PixelWidth; c.Overlay.Height = b.PixelHeight;
            c.FitToView();
        }
        else { c.Root.Width = c.Root.Height = 0; }
    }

    private static void OnViewOffsetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var c = (AnnotationCanvas)d; var p = (Point)e.NewValue;
        c.BoxTranslate.X = -p.X; c.BoxTranslate.Y = -p.Y;
    }

    private static void OnSelectedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is BoxAnnotation o) o.IsSelected = false;
        if (e.NewValue is BoxAnnotation n) n.IsSelected = true;
    }

    private static void OnZoomChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var c = (AnnotationCanvas)d;
        var z = Math.Clamp((double)e.NewValue, 0.05, 40);
        c.Scale.ScaleX = c.Scale.ScaleY = z;
        // 화면상 선 굵기를 일정하게 유지
        c.StrokeThickness = 1.5 / z;
        c.SelectedStrokeThickness = 3.0 / z;
    }

    public void FitToView()
    {
        if (ImageSource is null) return;
        var vw = Scroller.ViewportWidth > 0 ? Scroller.ViewportWidth : ActualWidth;
        var vh = Scroller.ViewportHeight > 0 ? Scroller.ViewportHeight : ActualHeight;
        if (vw <= 0 || vh <= 0) { Dispatcher.BeginInvoke(FitToView, System.Windows.Threading.DispatcherPriority.Loaded); return; }
        Zoom = Math.Min(vw / ImageSource.PixelWidth, vh / ImageSource.PixelHeight) * 0.98;
    }

    /// <summary>원본 좌표의 점이 뷰포트 중앙에 오도록 스크롤한다. zoom 을 주면 먼저 배율을 바꾼다.</summary>
    public void CenterOn(double imgX, double imgY, double? zoom = null)
    {
        if (ImageSource is null) return;
        if (zoom is { } z) Zoom = z;
        Scroller.UpdateLayout();
        var dx = (imgX - ViewOffset.X) * Zoom; var dy = (imgY - ViewOffset.Y) * Zoom;
        Scroller.ScrollToHorizontalOffset(dx - Scroller.ViewportWidth / 2);
        Scroller.ScrollToVerticalOffset(dy - Scroller.ViewportHeight / 2);
    }

    /// <summary>원본 좌표의 사각형이 뷰포트 밖에 있으면 중앙에 오도록 스크롤한다. 이미 보이면 아무것도 하지 않는다.</summary>
    public void EnsureVisible(double imgX, double imgY, double imgW, double imgH)
    {
        if (ImageSource is null || Scroller.ViewportWidth <= 0) return;
        var x1 = (imgX - ViewOffset.X) * Zoom; var y1 = (imgY - ViewOffset.Y) * Zoom;
        var x2 = x1 + imgW * Zoom; var y2 = y1 + imgH * Zoom;
        var visible = x1 >= Scroller.HorizontalOffset && x2 <= Scroller.HorizontalOffset + Scroller.ViewportWidth
                   && y1 >= Scroller.VerticalOffset && y2 <= Scroller.VerticalOffset + Scroller.ViewportHeight;
        if (!visible) CenterOn(imgX + imgW / 2, imgY + imgH / 2);
    }

    private void Scroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        e.Handled = true;
        var factor = e.Delta > 0 ? 1.15 : 1 / 1.15;
        var before = e.GetPosition(Overlay);
        Zoom *= factor;
        // 마우스 위치 기준 확대: 스크롤 오프셋 보정
        Scroller.UpdateLayout();
        var after = e.GetPosition(Overlay);
        Scroller.ScrollToHorizontalOffset(Scroller.HorizontalOffset + (before.X - after.X) * Zoom);
        Scroller.ScrollToVerticalOffset(Scroller.VerticalOffset + (before.Y - after.Y) * Zoom);
    }

    private void Overlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        if (ImageSource is null) return;
        _dragStart = e.GetPosition(Overlay);
        _dragging = true;
        Overlay.CaptureMouse();
        Rubber.Visibility = Visibility.Collapsed;
    }

    private void Overlay_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || IsReadOnly) return;
        var p = e.GetPosition(Overlay);
        var r = MakeRect(_dragStart, p);
        if (r.Width < MinBoxPx && r.Height < MinBoxPx) return;
        Canvas.SetLeft(Rubber, r.X); Canvas.SetTop(Rubber, r.Y);
        Rubber.Width = r.Width; Rubber.Height = r.Height;
        Rubber.StrokeThickness = 1 / Math.Max(Zoom, 0.01);
        Rubber.Visibility = Visibility.Visible;
    }

    private void Overlay_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        Overlay.ReleaseMouseCapture();
        Rubber.Visibility = Visibility.Collapsed;
        var p = e.GetPosition(Overlay);
        var r = MakeRect(_dragStart, p);

        if (r.Width < MinBoxPx || r.Height < MinBoxPx)
        {
            // 클릭 → 선택
            SelectedBox = HitTest(p);
            return;
        }
        if (IsReadOnly || Boxes is null) return;

        var cls = CurrentClass;
        var box = new BoxAnnotation
        {
            X = r.X + ViewOffset.X, Y = r.Y + ViewOffset.Y, Width = r.Width, Height = r.Height,
            ClassId = cls?.Id ?? 0, ColorHex = cls?.ColorHex ?? "#00FF00",
            IsPredicted = false, Confidence = 1f,
        };
        Boxes.Add(box);
        SelectedBox = box;
        BoxCreated?.Invoke(this, box);
    }

    private Rect MakeRect(Point a, Point b)
    {
        var w = ImageSource?.PixelWidth ?? double.MaxValue;
        var h = ImageSource?.PixelHeight ?? double.MaxValue;
        var x1 = Math.Clamp(Math.Min(a.X, b.X), 0, w); var x2 = Math.Clamp(Math.Max(a.X, b.X), 0, w);
        var y1 = Math.Clamp(Math.Min(a.Y, b.Y), 0, h); var y2 = Math.Clamp(Math.Max(a.Y, b.Y), 0, h);
        return new Rect(x1, y1, x2 - x1, y2 - y1);
    }

    private BoxAnnotation? HitTest(Point p)
    {
        if (Boxes is null) return null;
        p = new Point(p.X + ViewOffset.X, p.Y + ViewOffset.Y);   // 표시 좌표 → 원본 좌표
        BoxAnnotation? best = null; var bestArea = double.MaxValue;
        var tol = 2 / Math.Max(Zoom, 0.01);
        foreach (var b in Boxes)
        {
            if (p.X < b.X - tol || p.X > b.X + b.Width + tol || p.Y < b.Y - tol || p.Y > b.Y + b.Height + tol) continue;
            var area = b.Width * b.Height;
            if (area < bestArea) { bestArea = area; best = b; }
        }
        return best;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (IsReadOnly) return;
        if (e.Key == Key.Delete && SelectedBox != null && Boxes != null)
        {
            Boxes.Remove(SelectedBox);
            SelectedBox = null;
            e.Handled = true;
        }
        else if (e.Key == Key.Escape) { SelectedBox = null; e.Handled = true; }
    }
}
