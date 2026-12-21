using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CellCounting.Models;

namespace CellCounting.Views;

public partial class InferenceView : UserControl
{
    public InferenceView() { InitializeComponent(); }

    /// <summary>캔버스에서 박스를 클릭하면 목록에서도 그 항목이 보이도록 스크롤한다.</summary>
    private void DetList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DetList.SelectedItem != null) DetList.ScrollIntoView(DetList.SelectedItem);
    }

    private void Fit_Click(object sender, RoutedEventArgs e) => Canvas.FitToView();

    /// <summary>결과 표의 행을 누르면 그 이미지를 보여 준다.</summary>
    private void Row_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ViewModels.InferenceViewModel.FrameRow row } && DataContext is ViewModels.InferenceViewModel vm) vm.SelectedFrame = row;
    }

    /// <summary>목록 항목 더블클릭: 이미지에서 그 박스를 중앙에 두고 확대한다.</summary>
    private void DetList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(DetList, e.OriginalSource as DependencyObject) is not ListBoxItem item) return;
        if (item.DataContext is BoxAnnotation b) Canvas.CenterOn(b.CenterX, b.CenterY, Math.Max(Canvas.Zoom, 3.0));
    }
}
