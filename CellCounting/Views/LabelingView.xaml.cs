using System.Windows;
using System.Windows.Controls;
using CellCounting.Models;
using CellCounting.ViewModels;

namespace CellCounting.Views;

public partial class LabelingView : UserControl
{
    public LabelingView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is LabelingViewModel o) o.BoxActivated -= OnBoxActivated;
            if (e.NewValue is LabelingViewModel n) n.BoxActivated += OnBoxActivated;
        };
    }

    private void Fit_Click(object sender, RoutedEventArgs e) => Canvas.FitToView();

    /// <summary>갤러리 썸네일 더블클릭: 박스가 화면 중앙에 오도록 4배로 확대한다.</summary>
    private void OnBoxActivated(object? sender, BoxAnnotation box)
        => Canvas.CenterOn(box.CenterX, box.CenterY, Math.Max(Canvas.Zoom, 4.0));
}
