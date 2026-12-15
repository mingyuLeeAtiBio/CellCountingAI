using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
            if (e.OldValue is LabelingViewModel o) { o.BoxActivated -= OnBoxActivated; o.PropertyChanged -= OnVmChanged; }
            if (e.NewValue is LabelingViewModel n) { n.BoxActivated += OnBoxActivated; n.PropertyChanged += OnVmChanged; }
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.F1) { ShowHelp(); e.Handled = true; } };
    }

    private void Fit_Click(object sender, RoutedEventArgs e) => Canvas.FitToView();

    private void Help_Click(object sender, RoutedEventArgs e) => ShowHelp();

    private void ShowHelp()
    {
        if (DataContext is not LabelingViewModel vm) return;
        new ShortcutHelpWindow(vm.Classes) { Owner = Window.GetWindow(this) }.ShowDialog();
        Gallery.FocusGallery();   // 닫은 뒤 바로 키보드 판정을 이어 갈 수 있게
    }

    /// <summary>갤러리 썸네일 더블클릭: 박스가 화면 중앙에 오도록 4배로 확대한다.</summary>
    private void OnBoxActivated(object? sender, BoxAnnotation box)
        => Canvas.CenterOn(box.CenterX, box.CenterY, Math.Max(Canvas.Zoom, 4.0));

    /// <summary>키보드로 박스를 넘길 때 그 박스가 이미지에서 보이지 않으면 보이는 곳으로 스크롤한다(배율은 바꾸지 않는다).</summary>
    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LabelingViewModel.SelectedBox) && sender is LabelingViewModel { SelectedBox: { } b })
            Canvas.EnsureVisible(b.X, b.Y, b.Width, b.Height);
    }
}
