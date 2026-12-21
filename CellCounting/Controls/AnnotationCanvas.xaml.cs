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
///  - 선택한 박스의 변/모서리 드래그: 크기 조절 (Esc 로 취소)
///  - 클릭: 박스 선택 (가장 작은 박스 우선)
///  - Delete: 선택 박스 삭제
///  - Ctrl+휠: 확대/축소
///  - 가운데 버튼 끌기: 화면 이동. 읽기 전용(측정 화면)이면 왼쪽 버튼 끌기도 이동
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

    public static readonly DependencyProperty SelectedStrokeMarginProperty =
        DependencyProperty.Register(nameof(SelectedStrokeMargin), typeof(Thickness), typeof(AnnotationCanvas), new PropertyMetadata(new Thickness(-3)));

    public static readonly DependencyProperty StrokeMarginProperty =
        DependencyProperty.Register(nameof(StrokeMargin), typeof(Thickness), typeof(AnnotationCanvas), new PropertyMetadata(new Thickness(-1.5)));

    public Thickness StrokeMargin { get => (Thickness)GetValue(StrokeMarginProperty); set => SetValue(StrokeMarginProperty, value); }
    public Thickness SelectedStrokeMargin { get => (Thickness)GetValue(SelectedStrokeMarginProperty); set => SetValue(SelectedStrokeMarginProperty, value); }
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

    /// <summary>사용자가 박스 크기를 바꿨을 때. Before 는 바꾸기 전 위치와 크기(원본 좌표).</summary>
    public event EventHandler<(BoxAnnotation Box, Rect Before)>? BoxResized;

    private BoxAnnotation? _resizing;
    private ResizeEdges _edges;
    private Rect _resizeFrom;
    /// <summary>화면에서 이보다 작게 보이는 박스는 손잡이를 숨긴다(전체 보기에서 세포를 가리거나 새 박스 그리기를 방해하지 않게).</summary>
    private const double MinResizeScreenPx = 24;

    private Point _dragStart;
    private bool _dragging;
    private const double MinBoxPx = 3;

    // ---------- 끌어서 이동(팬) ----------
    // 가운데 버튼 끌기: 언제나 이동. 왼쪽 버튼 끌기: 읽기 전용(측정 화면)일 때만 이동하고, 조금만 움직였으면 클릭(세포 선택)으로 본다.
    private bool _panPending;   // 왼쪽 버튼을 눌렀지만 아직 클릭인지 이동인지 모름
    private bool _panning;
    private Point _panStart;    // Scroller 기준 화면 좌표(내용이 움직여도 흔들리지 않는다)
    private double _panFromH, _panFromV;
    /// <summary>왼쪽 버튼이 이 거리(화면 px)보다 많이 움직이면 클릭이 아니라 이동으로 본다.</summary>
    private const double PanThresholdPx = 5;

    public AnnotationCanvas()
    {
        InitializeComponent();
        PreviewKeyDown += OnPreviewKeyDown;
        Scroller.PreviewMouseDown += Scroller_PreviewMouseDown;
        Scroller.PreviewMouseUp += Scroller_PreviewMouseUp;
        PreviewMouseMove += OnPreviewMouseMovePan;
        LostMouseCapture += (_, _) => { if (Mouse.Captured is null) EndPan(); };
    }

    private void BeginPan(Point screen, bool pending)
    {
        _panStart = screen; _panFromH = Scroller.HorizontalOffset; _panFromV = Scroller.VerticalOffset;
        _panPending = pending; _panning = !pending;
        if (_panning) Cursor = Cursors.SizeAll;
    }

    private void EndPan()
    {
        if (!_panning && !_panPending) return;
        _panning = _panPending = false;
        Cursor = null;
    }

    private void Scroller_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || _dragging || ImageSource is null) return;
        Focus();
        BeginPan(e.GetPosition(Scroller), pending: false);
        Scroller.CaptureMouse();
        e.Handled = true;
    }

    private void Scroller_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || !_panning) return;
        EndPan();
        Scroller.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnPreviewMouseMovePan(object sender, MouseEventArgs e)
    {
        if (!_panPending && !_panning) return;
        var d = e.GetPosition(Scroller) - _panStart;
        if (_panPending)
        {
            if (d.Length < PanThresholdPx) return;
            _panPending = false; _panning = true; Cursor = Cursors.SizeAll;
        }
        Scroller.ScrollToHorizontalOffset(_panFromH - d.X);
        Scroller.ScrollToVerticalOffset(_panFromV - d.Y);
        e.Handled = true;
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
        c.UpdateHandles();
    }

    private static void OnSelectedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var c = (AnnotationCanvas)d;
        c.CancelResize();   // 끄는 중에 선택이 바뀌면(숫자키 판정 등) 바꾸던 크기는 버린다
        if (e.OldValue is BoxAnnotation o) { o.IsSelected = false; o.PropertyChanged -= c.OnSelectedBoxMoved; }
        if (e.NewValue is BoxAnnotation n) { n.IsSelected = true; n.PropertyChanged += c.OnSelectedBoxMoved; }
        c.UpdateHandles();
    }

    private static void OnZoomChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var c = (AnnotationCanvas)d;
        var z = Math.Clamp((double)e.NewValue, 0.05, 40);
        c.Scale.ScaleX = c.Scale.ScaleY = z;
        // 화면상 선 굵기를 일정하게 유지
        c.StrokeThickness = 2.0 / z;
        c.SelectedStrokeThickness = 3.0 / z;
        c.StrokeMargin = new Thickness(-2.0 / z);
        c.SelectedStrokeMargin = new Thickness(-3.0 / z);
        c.UpdateHandles();
    }

    /// <summary>사용자가 아니라 코드(화면 맞춤, 선택 따라가기)가 배율을 바꾸는 중인지.</summary>
    public bool IsAutoZooming { get; private set; }
    /// <summary>드래그로 새 박스를 만드는 중인지. 이때의 선택 변경은 화면을 움직이지 않아야 한다.</summary>
    public bool IsCreatingBox { get; private set; }

    private void SetZoomAuto(double z) { IsAutoZooming = true; try { Zoom = z; } finally { IsAutoZooming = false; } }

    /// <summary>원본 픽셀 px 만큼이 캔버스의 짧은 변에 들어오는 배율.</summary>
    public double ZoomToShow(double px) => Math.Clamp(Math.Min(ActualWidth, ActualHeight) / Math.Max(1, px), 0.5, 16);

    public void FitToView()
    {
        if (ImageSource is null) return;
        var vw = Scroller.ViewportWidth > 0 ? Scroller.ViewportWidth : ActualWidth;
        var vh = Scroller.ViewportHeight > 0 ? Scroller.ViewportHeight : ActualHeight;
        if (vw <= 0 || vh <= 0) { Dispatcher.BeginInvoke(FitToView, System.Windows.Threading.DispatcherPriority.Loaded); return; }
        SetZoomAuto(Math.Min(vw / ImageSource.PixelWidth, vh / ImageSource.PixelHeight) * 0.98);
    }

    /// <summary>원본 좌표의 점이 뷰포트 중앙에 오도록 스크롤한다. zoom 을 주면 먼저 배율을 바꾼다.</summary>
    public void CenterOn(double imgX, double imgY, double? zoom = null)
    {
        if (ImageSource is null) return;
        if (zoom is { } z) SetZoomAuto(z);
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

    // ---------- 크기 조절 ----------

    private static Rect RectOf(BoxAnnotation b) => new(b.X, b.Y, b.Width, b.Height);

    private bool CanResizeSelected => !IsReadOnly && SelectedBox is { } b && Math.Min(b.Width, b.Height) * Zoom >= MinResizeScreenPx;

    /// <summary>표시 좌표의 점이 선택 박스의 어느 변(모서리) 위인지.</summary>
    private ResizeEdges EdgesAt(Point p)
        => CanResizeSelected ? BoxResize.HitEdges(RectOf(SelectedBox!), p + (Vector)ViewOffset, 7 / Zoom) : ResizeEdges.None;

    private void OnSelectedBoxMoved(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(BoxAnnotation.X) or nameof(BoxAnnotation.Y) or nameof(BoxAnnotation.Width) or nameof(BoxAnnotation.Height)) UpdateHandles();
    }

    private void UpdateHandles()
    {
        Handles.Visibility = CanResizeSelected ? Visibility.Visible : Visibility.Collapsed;
        if (!CanResizeSelected) return;
        // 손잡이는 바깥에 그린 선택 테두리의 중심에 둔다(화면상 크기 일정)
        var r = RectOf(SelectedBox!); r.Offset(-ViewOffset.X, -ViewOffset.Y); r.Inflate(1.5 / Zoom, 1.5 / Zoom);
        var s = 8 / Zoom; var i = 0;
        foreach (var corner in new[] { r.TopLeft, r.TopRight, r.BottomLeft, r.BottomRight })
        {
            var h = (System.Windows.Shapes.Rectangle)Handles.Children[i++];
            h.Width = h.Height = s; h.StrokeThickness = 1 / Zoom;
            Canvas.SetLeft(h, corner.X - s / 2); Canvas.SetTop(h, corner.Y - s / 2);
        }
    }

    private static void SetRect(BoxAnnotation b, Rect r) { b.X = r.X; b.Y = r.Y; b.Width = r.Width; b.Height = r.Height; }

    private void CancelResize()
    {
        if (_resizing is not { } b) return;
        _resizing = null; _dragging = false;
        SetRect(b, _resizeFrom);
        Overlay.ReleaseMouseCapture();
    }

    /// <summary>다른 창으로 넘어가는 등 마우스를 놓친 경우: 하던 드래그를 없던 일로 한다.</summary>
    private void Overlay_LostMouseCapture(object sender, MouseEventArgs e)
    {
        CancelResize();
        _dragging = false; Rubber.Visibility = Visibility.Collapsed;
    }

    private void Overlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        if (ImageSource is null || _panning) return;
        Overlay.CaptureMouse();
        if (IsReadOnly) BeginPan(e.GetPosition(Scroller), pending: true);
        PointerDown(e.GetPosition(Overlay));
    }

    // 아래 세 메서드가 마우스 동작의 본체다. 좌표는 표시 이미지 기준(테스트에서 직접 부를 수 있게 나눴다).
    public void PointerDown(Point p)
    {
        _dragStart = p;
        _dragging = true;
        Rubber.Visibility = Visibility.Collapsed;
        _edges = EdgesAt(p);
        if (_edges != ResizeEdges.None) { _resizing = SelectedBox; _resizeFrom = RectOf(_resizing!); }
    }

    private void Overlay_MouseMove(object sender, MouseEventArgs e) => PointerMove(e.GetPosition(Overlay));

    public void PointerMove(Point p)
    {
        if (!_dragging)
        {
            Overlay.Cursor = EdgesAt(p) switch
            {
                ResizeEdges.Left or ResizeEdges.Right => Cursors.SizeWE,
                ResizeEdges.Top or ResizeEdges.Bottom => Cursors.SizeNS,
                ResizeEdges.Left | ResizeEdges.Top or ResizeEdges.Right | ResizeEdges.Bottom => Cursors.SizeNWSE,
                ResizeEdges.Right | ResizeEdges.Top or ResizeEdges.Left | ResizeEdges.Bottom => Cursors.SizeNESW,
                _ => null,
            };
            return;
        }
        if (IsReadOnly) return;
        if (_resizing is { } b)
        {
            if (ImageSource is null) return;
            var bounds = new Rect(ViewOffset.X, ViewOffset.Y, ImageSource.PixelWidth, ImageSource.PixelHeight);
            SetRect(b, BoxResize.Drag(_resizeFrom, _edges, p - _dragStart, bounds, MinBoxPx));
            return;
        }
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
        if (_panning)
        {
            // 끌어서 이동한 것이므로 선택은 바꾸지 않는다
            _dragging = false;
            EndPan();
            Overlay.ReleaseMouseCapture();
            return;
        }
        EndPan();
        PointerUp(e.GetPosition(Overlay));
        Overlay.ReleaseMouseCapture();
    }

    public void PointerUp(Point p)
    {
        if (!_dragging) return;
        if (_resizing is { } b)
        {
            PointerMove(p);
            _resizing = null; _dragging = false;
            if (RectOf(b) != _resizeFrom) { BoxResized?.Invoke(this, (b, _resizeFrom)); return; }
        }
        _dragging = false;
        Rubber.Visibility = Visibility.Collapsed;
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
        IsCreatingBox = true;
        try { Boxes.Add(box); SelectedBox = box; } finally { IsCreatingBox = false; }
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
        if (e.Key == Key.Escape && _resizing != null) { CancelResize(); e.Handled = true; return; }
        if (e.Key == Key.Delete && SelectedBox != null && Boxes != null)
        {
            Boxes.Remove(SelectedBox);
            SelectedBox = null;
            e.Handled = true;
        }
        else if (e.Key == Key.Escape) { SelectedBox = null; e.Handled = true; }
    }
}
