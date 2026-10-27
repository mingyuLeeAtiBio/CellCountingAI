using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CellCounting.Models;
using CellCounting.ViewModels;

namespace CellCounting.Controls;

/// <summary>
/// 클래스 하나의 썸네일 갤러리(머리글 + WrapPanel ListBox). 드래그 원본이자 드롭 대상이다.
/// 갤러리 스트립(시안 A)의 칸 하나로 쓰이고, 정렬 보드(시안 B)의 세로 열로도 그대로 쓸 수 있다.
/// </summary>
public partial class ClassGallery : UserControl
{
    public static readonly DependencyProperty BinProperty =
        DependencyProperty.Register(nameof(Bin), typeof(ClassBin), typeof(ClassGallery));
    public static readonly DependencyProperty SelectedBoxProperty =
        DependencyProperty.Register(nameof(SelectedBox), typeof(BoxAnnotation), typeof(ClassGallery),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSelectedBoxChanged));
    public static readonly DependencyProperty DropCommandProperty =
        DependencyProperty.Register(nameof(DropCommand), typeof(ICommand), typeof(ClassGallery));
    public static readonly DependencyProperty ActivateCommandProperty =
        DependencyProperty.Register(nameof(ActivateCommand), typeof(ICommand), typeof(ClassGallery));
    public static readonly DependencyProperty ThumbnailSizeProperty =
        DependencyProperty.Register(nameof(ThumbnailSize), typeof(double), typeof(ClassGallery), new PropertyMetadata(48.0));

    public ClassBin? Bin { get => (ClassBin?)GetValue(BinProperty); set => SetValue(BinProperty, value); }
    public BoxAnnotation? SelectedBox { get => (BoxAnnotation?)GetValue(SelectedBoxProperty); set => SetValue(SelectedBoxProperty, value); }
    /// <summary>드롭 시 BoxDropArgs(boxes, Bin.Class) 로 실행.</summary>
    public ICommand? DropCommand { get => (ICommand?)GetValue(DropCommandProperty); set => SetValue(DropCommandProperty, value); }
    /// <summary>썸네일 더블클릭 시 BoxAnnotation 으로 실행.</summary>
    public ICommand? ActivateCommand { get => (ICommand?)GetValue(ActivateCommandProperty); set => SetValue(ActivateCommandProperty, value); }
    public double ThumbnailSize { get => (double)GetValue(ThumbnailSizeProperty); set => SetValue(ThumbnailSizeProperty, value); }

    private bool _syncing;

    public ClassGallery() { InitializeComponent(); }

    /// <summary>외부(캔버스나 다른 갤러리)에서 선택이 바뀌면 이 갤러리의 선택을 맞춘다. 이 갤러리에 없는 박스면 선택을 비운다.</summary>
    private static void OnSelectedBoxChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var g = (ClassGallery)d;
        if (g._syncing) return;
        g._syncing = true;
        try
        {
            if (e.NewValue is BoxAnnotation b && g.List.Items.Contains(b))
            {
                if (!ReferenceEquals(g.List.SelectedItem, b) || g.List.SelectedItems.Count != 1) { g.List.SelectedItem = b; }
                g.List.ScrollIntoView(b);
            }
            else if (g.List.SelectedItems.Count > 0) g.List.UnselectAll();
        }
        finally { g._syncing = false; }
    }

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        if (e.AddedItems.Count > 0 && e.AddedItems[^1] is BoxAnnotation b)
        {
            _syncing = true;
            try { SelectedBox = b; } finally { _syncing = false; }
        }
    }

    private void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(List, e.OriginalSource as DependencyObject) is not ListBoxItem item) return;
        if (item.DataContext is not BoxAnnotation b) return;
        if (ActivateCommand?.CanExecute(b) == true) ActivateCommand.Execute(b);
    }
}
