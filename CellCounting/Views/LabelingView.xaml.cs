using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using CellCounting.Models;
using CellCounting.ViewModels;

namespace CellCounting.Views;

public partial class LabelingView : UserControl
{
    /// <summary>사용자가 확대 중에 직접 맞춘 배율. null 이면 세포 크기에 맞춰 자동으로 정한다.</summary>
    private double? _followZoom;
    private bool _followPending;
    private readonly InputBinding[] _shortcuts;

    public LabelingView()
    {
        InitializeComponent();
        _shortcuts = InputBindings.Cast<InputBinding>().ToArray();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is LabelingViewModel o) { o.BoxActivated -= OnBoxActivated; o.PropertyChanged -= OnVmChanged; }
            if (e.NewValue is LabelingViewModel n) { n.BoxActivated += OnBoxActivated; n.PropertyChanged += OnVmChanged; }
        };
        PreviewKeyDown += OnPreviewKeyDown;
        Canvas.BoxResized += (_, r) => (DataContext as LabelingViewModel)?.OnBoxResized(r.Box, r.Before);
    }

    // ---------- 키 입력 ----------

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F1) { ShowHelp(); e.Handled = true; return; }

        // 입력칸에서는 한 글자 단축키를 끈다. 켜 두면 1~5, A, C, D, F, P, Space 가 입력되지 않고 단축키로 실행된다.
        var typing = e.OriginalSource is TextBoxBase;
        SetShortcuts(!typing);
        if (typing)
        {
            if (e.Key == Key.Enter && e.OriginalSource is TextBox t)
            {
                t.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();   // Enter = 값 적용
                e.Handled = true;
            }
            return;
        }

        // 캔버스에서도 갤러리와 같은 키로 판정한다. 선택이 없을 때의 숫자키는 새로 그릴 박스의 클래스를 고르는 원래 동작으로 남긴다.
        if (e.OriginalSource is not DependencyObject src || !(ReferenceEquals(src, Canvas) || Canvas.IsAncestorOf(src))) return;
        var digit = e.Key is >= Key.D1 and <= Key.D9 or >= Key.NumPad1 and <= Key.NumPad9;
        if (digit && Canvas.SelectedBox is null) return;
        Gallery.HandleLabelKey(e);
    }

    private void SetShortcuts(bool on)
    {
        if (on == InputBindings.Count > 0) return;
        if (on) InputBindings.AddRange(_shortcuts); else InputBindings.Clear();
    }

    /// <summary>버튼을 누른 뒤 바로 숫자키로 판정할 수 있게 캔버스로 포커스를 옮긴다.</summary>
    private void FocusCanvas_Click(object sender, RoutedEventArgs e) => Canvas.Focus();

    private void Help_Click(object sender, RoutedEventArgs e) => ShowHelp();

    private void ShowHelp()
    {
        if (DataContext is not LabelingViewModel vm) return;
        new ShortcutHelpWindow(vm.Classes) { Owner = Window.GetWindow(this) }.ShowDialog();
        Canvas.Focus();   // 닫은 뒤 바로 키보드 판정을 이어 갈 수 있게
    }

    // ---------- 선택한 세포 따라가기 ----------

    /// <summary>갤러리 썸네일 더블클릭: 전체 보기였더라도 그 세포를 확대한다.</summary>
    private void OnBoxActivated(object? sender, BoxAnnotation box)
    {
        if (sender is LabelingViewModel vm) vm.IsOverview = false;
        ScheduleFollow();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not LabelingViewModel vm) return;
        switch (e.PropertyName)
        {
            case nameof(LabelingViewModel.SelectedBox):
                if (vm.SelectedBox != null && !Canvas.IsCreatingBox) ScheduleFollow();
                break;
            case nameof(LabelingViewModel.CurrentBitmap):   // 새 이미지가 들어오면 캔버스가 전체 보기로 맞추므로 다시 따라간다
                ScheduleFollow();
                break;
            case nameof(LabelingViewModel.IsBusy):
                if (!vm.IsBusy && _followPending) ScheduleFollow();
                break;
            case nameof(LabelingViewModel.IsOverview):
                if (vm.IsOverview) Canvas.FitToView(); else ScheduleFollow();
                break;
            case nameof(LabelingViewModel.Zoom):
                if (!Canvas.IsAutoZooming && !vm.IsOverview && vm.SelectedBox != null) _followZoom = vm.Zoom;
                break;
        }
    }

    /// <summary>비트맵과 좌표가 모두 갱신된 뒤 한 번만 움직인다. 이미지를 바꾸는 중(IsBusy)이면 끝날 때까지 미룬다.</summary>
    private void ScheduleFollow()
    {
        _followPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            if (!_followPending || DataContext is not LabelingViewModel { IsBusy: false } vm) return;
            _followPending = false;
            if (vm.SelectedBox is not { } b) return;
            if (vm.IsOverview) { Canvas.EnsureVisible(b.X, b.Y, b.Width, b.Height); return; }
            // 기본 배율: 세포가 캔버스 짧은 변의 1/4 보다 조금 작게. 주변 배경과 이웃 세포가 함께 보인다.
            var window = vm.CellWindowPx > 0 ? vm.CellWindowPx : 2 * Math.Max(b.Width, b.Height);
            Canvas.CenterOn(b.CenterX, b.CenterY, _followZoom ?? Canvas.ZoomToShow(2.88 * window));
        });
    }
}
