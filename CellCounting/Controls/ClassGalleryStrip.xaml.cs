using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CellCounting.Models;

namespace CellCounting.Controls;

/// <summary>클래스별 <see cref="ClassGallery"/> 를 가로로 나란히 두는 스트립(시안 A). Bins 에 ClassBin 목록을 바인딩한다.</summary>
public partial class ClassGalleryStrip : UserControl
{
    public static readonly DependencyProperty BinsProperty =
        DependencyProperty.Register(nameof(Bins), typeof(IEnumerable), typeof(ClassGalleryStrip));
    public static readonly DependencyProperty SelectedBoxProperty =
        DependencyProperty.Register(nameof(SelectedBox), typeof(BoxAnnotation), typeof(ClassGalleryStrip),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
    public static readonly DependencyProperty DropCommandProperty =
        DependencyProperty.Register(nameof(DropCommand), typeof(ICommand), typeof(ClassGalleryStrip));
    public static readonly DependencyProperty ActivateCommandProperty =
        DependencyProperty.Register(nameof(ActivateCommand), typeof(ICommand), typeof(ClassGalleryStrip));
    public static readonly DependencyProperty ThumbnailSizeProperty =
        DependencyProperty.Register(nameof(ThumbnailSize), typeof(double), typeof(ClassGalleryStrip), new PropertyMetadata(48.0));
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(ClassGalleryStrip), new PropertyMetadata("현재 이미지 박스 갤러리"));

    public IEnumerable? Bins { get => (IEnumerable?)GetValue(BinsProperty); set => SetValue(BinsProperty, value); }
    public BoxAnnotation? SelectedBox { get => (BoxAnnotation?)GetValue(SelectedBoxProperty); set => SetValue(SelectedBoxProperty, value); }
    public ICommand? DropCommand { get => (ICommand?)GetValue(DropCommandProperty); set => SetValue(DropCommandProperty, value); }
    public ICommand? ActivateCommand { get => (ICommand?)GetValue(ActivateCommandProperty); set => SetValue(ActivateCommandProperty, value); }
    public double ThumbnailSize { get => (double)GetValue(ThumbnailSizeProperty); set => SetValue(ThumbnailSizeProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    public ClassGalleryStrip() { InitializeComponent(); }
}
