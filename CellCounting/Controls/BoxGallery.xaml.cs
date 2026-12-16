using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CellCounting.Models;

namespace CellCounting.Controls;

/// <summary>
/// 모든 박스를 한 목록에 보여 주는 통합 갤러리. 키보드로 빠르게 판정하는 것이 목적이다.
///   Tab / Shift+Tab : 다음 / 이전 박스 (NextCommand / PrevCommand)
///   1~9             : 그 번호의 클래스로 판정 (LabelCommand, 인수 = 클래스 Id = 숫자-1)
///   0 / Backspace   : 미확정으로 되돌리기 (UnlabelCommand)
///   Delete          : 박스 삭제 (DeleteCommand)
///   방향키           : 목록 안에서 이동(ListBox 기본 동작)
/// 그 밖의 키는 건드리지 않으므로 화면의 다른 단축키(A/D/C/P/Space/Ctrl+Z 등)는 그대로 동작한다.
/// </summary>
public partial class BoxGallery : UserControl
{
    public static readonly DependencyProperty ItemsSourceProperty =
        DependencyProperty.Register(nameof(ItemsSource), typeof(IEnumerable), typeof(BoxGallery));
    public static readonly DependencyProperty SelectedBoxProperty =
        DependencyProperty.Register(nameof(SelectedBox), typeof(BoxAnnotation), typeof(BoxGallery),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
    public static readonly DependencyProperty ThumbnailSizeProperty =
        DependencyProperty.Register(nameof(ThumbnailSize), typeof(double), typeof(BoxGallery), new PropertyMetadata(56.0));
    public static readonly DependencyProperty LabelCommandProperty = DependencyProperty.Register(nameof(LabelCommand), typeof(ICommand), typeof(BoxGallery));
    public static readonly DependencyProperty UnlabelCommandProperty = DependencyProperty.Register(nameof(UnlabelCommand), typeof(ICommand), typeof(BoxGallery));
    public static readonly DependencyProperty NextCommandProperty = DependencyProperty.Register(nameof(NextCommand), typeof(ICommand), typeof(BoxGallery));
    public static readonly DependencyProperty PrevCommandProperty = DependencyProperty.Register(nameof(PrevCommand), typeof(ICommand), typeof(BoxGallery));
    public static readonly DependencyProperty DeleteCommandProperty = DependencyProperty.Register(nameof(DeleteCommand), typeof(ICommand), typeof(BoxGallery));
    public static readonly DependencyProperty ActivateCommandProperty = DependencyProperty.Register(nameof(ActivateCommand), typeof(ICommand), typeof(BoxGallery));

    public IEnumerable? ItemsSource { get => (IEnumerable?)GetValue(ItemsSourceProperty); set => SetValue(ItemsSourceProperty, value); }
    public BoxAnnotation? SelectedBox { get => (BoxAnnotation?)GetValue(SelectedBoxProperty); set => SetValue(SelectedBoxProperty, value); }
    public double ThumbnailSize { get => (double)GetValue(ThumbnailSizeProperty); set => SetValue(ThumbnailSizeProperty, value); }
    public ICommand? LabelCommand { get => (ICommand?)GetValue(LabelCommandProperty); set => SetValue(LabelCommandProperty, value); }
    public ICommand? UnlabelCommand { get => (ICommand?)GetValue(UnlabelCommandProperty); set => SetValue(UnlabelCommandProperty, value); }
    public ICommand? NextCommand { get => (ICommand?)GetValue(NextCommandProperty); set => SetValue(NextCommandProperty, value); }
    public ICommand? PrevCommand { get => (ICommand?)GetValue(PrevCommandProperty); set => SetValue(PrevCommandProperty, value); }
    public ICommand? DeleteCommand { get => (ICommand?)GetValue(DeleteCommandProperty); set => SetValue(DeleteCommandProperty, value); }
    /// <summary>썸네일 더블클릭 시 BoxAnnotation 으로 실행.</summary>
    public ICommand? ActivateCommand { get => (ICommand?)GetValue(ActivateCommandProperty); set => SetValue(ActivateCommandProperty, value); }

    public BoxGallery() { InitializeComponent(); }

    /// <summary>갤러리에 키보드 포커스를 준다(선택된 항목이 있으면 그 항목에).</summary>
    public void FocusGallery()
    {
        if (List.SelectedItem != null && List.ItemContainerGenerator.ContainerFromItem(List.SelectedItem) is ListBoxItem item) item.Focus();
        else List.Focus();
    }

    private static void Run(ICommand? cmd, object? param = null) { if (cmd?.CanExecute(param) == true) cmd.Execute(param); }

    private void List_PreviewKeyDown(object sender, KeyEventArgs e) => HandleLabelKey(e);

    /// <summary>판정 키를 처리한다. 캔버스에 포커스가 있을 때도 화면이 이 메서드를 불러 같은 키가 같은 동작을 한다.</summary>
    public void HandleLabelKey(KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        if ((mods & (ModifierKeys.Control | ModifierKeys.Alt)) != 0) return;   // Ctrl+Z 등은 화면 단축키에 맡긴다
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Tab) { Run((mods & ModifierKeys.Shift) != 0 ? PrevCommand : NextCommand); e.Handled = true; return; }
        if ((mods & ModifierKeys.Shift) != 0) return;

        var digit = key switch
        {
            >= Key.D0 and <= Key.D9 => key - Key.D0,
            >= Key.NumPad0 and <= Key.NumPad9 => key - Key.NumPad0,
            _ => -1,
        };
        if (digit >= 1) { Run(LabelCommand, digit - 1); e.Handled = true; }             // 1 → 클래스 Id 0
        else if (digit == 0 || key == Key.Back) { Run(UnlabelCommand); e.Handled = true; }
        else if (key == Key.Delete) { Run(DeleteCommand); e.Handled = true; }
    }

    /// <summary>선택이 바뀌면(키 입력, 캔버스 클릭) 그 항목이 보이도록 스크롤하고, 갤러리가 포커스를 갖고 있으면 포커스도 옮긴다.</summary>
    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var item = List.SelectedItem;
        if (item is null) return;
        var hadFocus = List.IsKeyboardFocusWithin;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!ReferenceEquals(List.SelectedItem, item)) return;
            List.ScrollIntoView(item);
            if (hadFocus && List.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem c) c.Focus();
        });
    }

    private void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(List, e.OriginalSource as DependencyObject) is ListBoxItem { DataContext: BoxAnnotation b })
            Run(ActivateCommand, b);
    }
}
