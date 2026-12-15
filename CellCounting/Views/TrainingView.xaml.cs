using System.Collections.Specialized;
using System.Windows.Controls;
using System.Windows.Threading;
using CellCounting.ViewModels;

namespace CellCounting.Views;

public partial class TrainingView : UserControl
{
    private bool _scrollPending;

    public TrainingView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is TrainingViewModel o) o.Log.CollectionChanged -= OnLogChanged;
            if (e.NewValue is TrainingViewModel n) n.Log.CollectionChanged += OnLogChanged;
        };
    }

    /// <summary>
    /// 로그가 추가되면 마지막 줄로 스크롤한다. CollectionChanged 처리 도중에 ScrollIntoView 를 부르면
    /// ListBox 가 아직 반영하지 못한 항목의 컨테이너를 만들다가 "ItemsControl 이 항목 소스와 일치하지 않습니다" 예외가 난다.
    /// 그래서 이벤트가 끝난 뒤(Dispatcher)로 미루고, 여러 줄이 연달아 와도 한 번만 스크롤한다.
    /// </summary>
    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || _scrollPending) return;
        _scrollPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _scrollPending = false;
            if (LogBox.Items.Count > 0) LogBox.ScrollIntoView(LogBox.Items[^1]);
        });
    }
}
