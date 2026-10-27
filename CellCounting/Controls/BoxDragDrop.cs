using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CellCounting.Models;
using CellCounting.ViewModels;

namespace CellCounting.Controls;

/// <summary>
/// 박스 썸네일 드래그앤드롭 첨부 동작. 어떤 ListBox 든 드래그 원본이 될 수 있고, 어떤 요소든 드롭 대상이 될 수 있다.
///   드래그 원본: &lt;ListBox ctrl:BoxDragDrop.IsDragSource="True" /&gt;  (선택된 항목들을 끌어감, 다중 선택 지원)
///   드롭 대상:   &lt;Border ctrl:BoxDragDrop.DropCommand="{Binding ChangeClassCommand}" ctrl:BoxDragDrop.DropParameter="{Binding Class}" /&gt;
/// 드롭 시 DropCommand 가 <see cref="BoxDropArgs"/>(박스 목록, DropParameter) 로 실행된다.
/// 드래그가 위에 있는 동안 IsDragOver 가 true 가 되어 스타일 트리거로 강조할 수 있다.
/// </summary>
public static class BoxDragDrop
{
    public const string DataFormat = "CellCounting.BoxAnnotations";

    // ---------- 드래그 원본 ----------

    public static readonly DependencyProperty IsDragSourceProperty = DependencyProperty.RegisterAttached(
        "IsDragSource", typeof(bool), typeof(BoxDragDrop), new PropertyMetadata(false, OnIsDragSourceChanged));
    public static bool GetIsDragSource(DependencyObject d) => (bool)d.GetValue(IsDragSourceProperty);
    public static void SetIsDragSource(DependencyObject d, bool v) => d.SetValue(IsDragSourceProperty, v);

    private static readonly DependencyProperty DragStartProperty = DependencyProperty.RegisterAttached(
        "DragStart", typeof(Point?), typeof(BoxDragDrop), new PropertyMetadata(null));

    private static void OnIsDragSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox list) return;
        if ((bool)e.NewValue)
        {
            list.PreviewMouseLeftButtonDown += OnSourceMouseDown;
            list.PreviewMouseMove += OnSourceMouseMove;
            list.PreviewMouseLeftButtonUp += OnSourceMouseUp;
        }
        else
        {
            list.PreviewMouseLeftButtonDown -= OnSourceMouseDown;
            list.PreviewMouseMove -= OnSourceMouseMove;
            list.PreviewMouseLeftButtonUp -= OnSourceMouseUp;
        }
    }

    private static void OnSourceMouseDown(object sender, MouseButtonEventArgs e)
    {
        var list = (ListBox)sender;
        // 항목 위에서 눌렀을 때만 드래그 후보
        var container = ItemsControl.ContainerFromElement(list, e.OriginalSource as DependencyObject) as ListBoxItem;
        list.SetValue(DragStartProperty, container != null ? e.GetPosition(list) : null);
    }

    private static void OnSourceMouseUp(object sender, MouseButtonEventArgs e) => ((ListBox)sender).SetValue(DragStartProperty, null);

    private static void OnSourceMouseMove(object sender, MouseEventArgs e)
    {
        var list = (ListBox)sender;
        if (e.LeftButton != MouseButtonState.Pressed || list.GetValue(DragStartProperty) is not Point start) return;
        var p = e.GetPosition(list);
        if (Math.Abs(p.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(p.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        list.SetValue(DragStartProperty, null);

        var boxes = list.SelectedItems.OfType<BoxAnnotation>().ToList();
        if (boxes.Count == 0) return;
        var data = new DataObject(DataFormat, boxes);
        DragDrop.DoDragDrop(list, data, DragDropEffects.Move);
    }

    // ---------- 드롭 대상 ----------

    public static readonly DependencyProperty DropCommandProperty = DependencyProperty.RegisterAttached(
        "DropCommand", typeof(ICommand), typeof(BoxDragDrop), new PropertyMetadata(null, OnDropCommandChanged));
    public static ICommand? GetDropCommand(DependencyObject d) => (ICommand?)d.GetValue(DropCommandProperty);
    public static void SetDropCommand(DependencyObject d, ICommand? v) => d.SetValue(DropCommandProperty, v);

    public static readonly DependencyProperty DropParameterProperty = DependencyProperty.RegisterAttached(
        "DropParameter", typeof(object), typeof(BoxDragDrop), new PropertyMetadata(null));
    public static object? GetDropParameter(DependencyObject d) => d.GetValue(DropParameterProperty);
    public static void SetDropParameter(DependencyObject d, object? v) => d.SetValue(DropParameterProperty, v);

    public static readonly DependencyProperty IsDragOverProperty = DependencyProperty.RegisterAttached(
        "IsDragOver", typeof(bool), typeof(BoxDragDrop), new PropertyMetadata(false));
    public static bool GetIsDragOver(DependencyObject d) => (bool)d.GetValue(IsDragOverProperty);
    public static void SetIsDragOver(DependencyObject d, bool v) => d.SetValue(IsDragOverProperty, v);

    private static void OnDropCommandChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UIElement el) return;
        if (e.NewValue != null)
        {
            el.AllowDrop = true;
            el.DragEnter += OnTargetDragOver;
            el.DragOver += OnTargetDragOver;
            el.DragLeave += OnTargetDragLeave;
            el.Drop += OnTargetDrop;
        }
        else
        {
            el.DragEnter -= OnTargetDragOver;
            el.DragOver -= OnTargetDragOver;
            el.DragLeave -= OnTargetDragLeave;
            el.Drop -= OnTargetDrop;
        }
    }

    private static void OnTargetDragOver(object sender, DragEventArgs e)
    {
        var el = (DependencyObject)sender;
        var ok = e.Data.GetDataPresent(DataFormat);
        e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
        SetIsDragOver(el, ok);
        e.Handled = true;
    }

    private static void OnTargetDragLeave(object sender, DragEventArgs e) => SetIsDragOver((DependencyObject)sender, false);

    private static void OnTargetDrop(object sender, DragEventArgs e)
    {
        var el = (DependencyObject)sender;
        SetIsDragOver(el, false);
        if (e.Data.GetData(DataFormat) is not List<BoxAnnotation> boxes || boxes.Count == 0) return;
        var cmd = GetDropCommand(el);
        var args = new BoxDropArgs(boxes, GetDropParameter(el));
        if (cmd?.CanExecute(args) == true) cmd.Execute(args);
        e.Handled = true;
    }
}
