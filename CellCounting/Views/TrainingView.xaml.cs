using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CellCounting.ViewModels;

namespace CellCounting.Views;

public partial class TrainingView : UserControl
{
    private bool _scrollPending;
    /// <summary>사용자가 로그를 위로 올려 읽는 중이 아니면 true. 이때만 새 줄을 따라 내려간다.</summary>
    private bool _followTail = true;
    private ScrollViewer? _logScroll;

    public TrainingView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is TrainingViewModel o) o.Log.CollectionChanged -= OnLogChanged;
            if (e.NewValue is TrainingViewModel n) n.Log.CollectionChanged += OnLogChanged;
        };
        // 화면 전환은 TabControl 이라 다른 화면에 다녀오면 로그 목록이 다시 붙으면서 스크롤이 맨 위로 돌아간다.
        // 다시 보일 때마다 맨 아래로 내린다.
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true) { _followTail = true; ScheduleScrollToEnd(); }
        };
    }

    /// <summary>
    /// 로그가 추가되면 마지막 줄로 스크롤한다. CollectionChanged 처리 도중에 스크롤하면
    /// ListBox 가 아직 반영하지 못한 항목의 컨테이너를 만들다가 "ItemsControl 이 항목 소스와 일치하지 않습니다" 예외가 난다.
    /// 그래서 이벤트가 끝난 뒤(Dispatcher)로 미루고, 여러 줄이 연달아 와도 한 번만 스크롤한다.
    /// 로그를 비우면(새 학습) 다시 따라가기 상태로 돌아간다.
    /// </summary>
    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset) { _followTail = true; return; }
        if (e.Action != NotifyCollectionChangedAction.Add || !_followTail) return;
        ScheduleScrollToEnd();
    }

    private void ScheduleScrollToEnd()
    {
        if (_scrollPending) return;
        _scrollPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _scrollPending = false;
            var sv = LogScroll();
            if (sv != null) sv.ScrollToEnd();
            else if (LogBox.Items.Count > 0) LogBox.ScrollIntoView(LogBox.Items[^1]);
        });
    }

    /// <summary>ListBox 템플릿 안의 ScrollViewer. 템플릿이 다시 만들어질 수 있어 매번 확인한다.</summary>
    private ScrollViewer? LogScroll()
    {
        if (_logScroll != null && _logScroll.IsDescendantOf(LogBox)) return _logScroll;
        if (_logScroll != null) _logScroll.ScrollChanged -= OnLogScrollChanged;
        _logScroll = FindChild<ScrollViewer>(LogBox);
        if (_logScroll != null) _logScroll.ScrollChanged += OnLogScrollChanged;
        return _logScroll;
    }

    /// <summary>사용자가 직접 스크롤했을 때(내용 크기 변화 없이 위치만 바뀜) 맨 아래 근처인지로 따라가기 여부를 정한다.</summary>
    private void OnLogScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0 || e.VerticalChange == 0) return;
        var sv = (ScrollViewer)sender;
        _followTail = sv.VerticalOffset >= sv.ScrollableHeight - 1;
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var c = VisualTreeHelper.GetChild(parent, i);
            if (c is T t) return t;
            if (FindChild<T>(c) is { } found) return found;
        }
        return null;
    }
}
