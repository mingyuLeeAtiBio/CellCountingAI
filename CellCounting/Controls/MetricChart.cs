using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace CellCounting.Controls;

/// <summary>학습 곡선용 초경량 라인 차트. 외부 차트 라이브러리 의존 없음.</summary>
public sealed class MetricChart : Canvas
{
    public static readonly DependencyProperty ValuesProperty =
        DependencyProperty.Register(nameof(Values), typeof(ObservableCollection<double>), typeof(MetricChart),
            new PropertyMetadata(null, OnValuesChanged));
    public static readonly DependencyProperty StrokeProperty =
        DependencyProperty.Register(nameof(Stroke), typeof(Brush), typeof(MetricChart), new PropertyMetadata(Brushes.DodgerBlue, (d, _) => ((MetricChart)d).Redraw()));
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(MetricChart), new PropertyMetadata("", (d, _) => ((MetricChart)d).Redraw()));

    public ObservableCollection<double>? Values { get => (ObservableCollection<double>?)GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    public MetricChart()
    {
        ClipToBounds = true;
        Background = Brushes.Transparent;
        SizeChanged += (_, _) => Redraw();
    }

    private static void OnValuesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var c = (MetricChart)d;
        if (e.OldValue is INotifyCollectionChanged o) o.CollectionChanged -= c.OnCollectionChanged;
        if (e.NewValue is INotifyCollectionChanged n) n.CollectionChanged += c.OnCollectionChanged;
        c.Redraw();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Redraw();

    private void Redraw()
    {
        Children.Clear();
        var w = ActualWidth; var h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        const double padL = 44, padR = 8, padT = 40, padB = 18;

        Children.Add(Text(Title, 0, 6, Sub, 14));
        var vals = Values;
        if (vals is null || vals.Count == 0) { Children.Add(Text("데이터 없음", padL, h / 2, Dim, 11)); return; }

        var min = vals.Min(); var max = vals.Max();
        if (Math.Abs(max - min) < 1e-9) { max = min + 1e-3; }
        var pw = w - padL - padR; var ph = h - padT - padB;
        double X(int i) => padL + (vals.Count == 1 ? pw / 2 : pw * i / (vals.Count - 1));
        double Y(double v) => padT + ph * (1 - (v - min) / (max - min));

        // 격자 및 축 라벨
        for (var k = 0; k <= 4; k++)
        {
            var v = min + (max - min) * k / 4; var y = Y(v);
            Children.Add(new Line { X1 = padL, X2 = w - padR, Y1 = y, Y2 = y, Stroke = Grid, StrokeThickness = 1 });
            Children.Add(Text(v.ToString("G3", CultureInfo.InvariantCulture), 2, y - 7, Dim, 10));
        }
        Children.Add(Text("1", padL, h - padB + 1, Dim, 10));
        Children.Add(Text(vals.Count.ToString(), w - padR - 20, h - padB + 1, Dim, 10));

        var poly = new Polyline { Stroke = Stroke, StrokeThickness = 2.5, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
        for (var i = 0; i < vals.Count; i++) poly.Points.Add(new Point(X(i), Y(vals[i])));
        Children.Add(poly);

        var last = vals[^1];
        var big = Text(last.ToString("G3", CultureInfo.InvariantCulture), 0, 0, Ink, 22);
        big.FontFamily = Mono; big.FontWeight = FontWeights.Medium; big.Width = w; big.TextAlignment = TextAlignment.Right;
        Children.Add(big);
    }

    // 디자인 토큰(Themes/Theme.xaml)과 같은 값
    private static readonly Brush Ink = Solid(0x16, 0x20, 0x2B), Sub = Solid(0x46, 0x53, 0x5F), Dim = Solid(0x55, 0x62, 0x70), Grid = Solid(0xED, 0xF0, 0xF3);
    private static FontFamily Mono => Application.Current?.TryFindResource("MonoFont") as FontFamily ?? new FontFamily("Consolas");
    private static Brush Solid(byte r, byte g, byte b) { var s = new SolidColorBrush(Color.FromRgb(r, g, b)); s.Freeze(); return s; }

    private static TextBlock Text(string s, double x, double y, Brush b, double size)
    {
        var t = new TextBlock { Text = s, Foreground = b, FontSize = size };
        SetLeft(t, x); SetTop(t, y);
        return t;
    }
}
