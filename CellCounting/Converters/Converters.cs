using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace CellCounting.Converters;

/// <summary>"#RRGGBB" → SolidColorBrush</summary>
public sealed class HexToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        try
        {
            if (value is string s && !string.IsNullOrWhiteSpace(s))
            {
                var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(s));
                b.Freeze();
                return b;
            }
        }
        catch { /* 잘못된 색상 문자열 */ }
        return Brushes.White;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>bool → Visibility (parameter "invert" 로 반전)</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var b = value is true;
        if (parameter is string p && p.Equals("invert", StringComparison.OrdinalIgnoreCase)) b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>null → Collapsed, 그 외 → Visible</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var visible = value is not null;
        if (parameter is string p && p.Equals("invert", StringComparison.OrdinalIgnoreCase)) visible = !visible;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
}

/// <summary>double 0~1 → "95.3 %"</summary>
public sealed class PercentConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is double d && !double.IsNaN(d) ? (d * 100).ToString("F1", culture) + " %" : "-";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>cells/mL 를 1.23E+06 형식으로</summary>
public sealed class ScientificConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is double d && !double.IsNaN(d) ? d.ToString("0.00E+00", culture) : "-";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>두 값이 같은 객체인지. 목록에서 "현재 고른 항목"을 강조할 때 쓴다.</summary>
public sealed class SameConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        => values.Length == 2 && values[0] is not null && ReferenceEquals(values[0], values[1]);
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>숫자 → 그 비율의 열 너비(*). live:dead 비율 막대에 쓴다. 0 이면 열이 사라진다.</summary>
public sealed class StarConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => new System.Windows.GridLength(Math.Max(0, System.Convert.ToDouble(value, CultureInfo.InvariantCulture)), System.Windows.GridUnitType.Star);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>선 모양 → 점선 배열. 파라미터 "predicted" 면 미확정 박스용 긴 파선.</summary>
public sealed class LineDashConverter : IValueConverter
{
    private static readonly System.Windows.Media.DoubleCollection Dashed = Frozen(4, 2.5), Dotted = Frozen(1, 2);
    private static System.Windows.Media.DoubleCollection Frozen(params double[] v) { var c = new System.Windows.Media.DoubleCollection(v); c.Freeze(); return c; }
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is CellCounting.Models.LineStyle s ? s switch { CellCounting.Models.LineStyle.Dashed => Dashed, CellCounting.Models.LineStyle.Dotted => Dotted, _ => null } : null;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>생존율(0~1) → "80.5" (% 기호 없이. 큰 숫자 표시용).</summary>
public sealed class PercentNumberConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is double d && !double.IsNaN(d) ? (d * 100).ToString("F1", CultureInfo.InvariantCulture) : "-";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
