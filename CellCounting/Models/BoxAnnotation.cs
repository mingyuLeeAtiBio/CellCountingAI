using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CellCounting.Models;

/// <summary>이미지 픽셀 좌표계의 바운딩박스 라벨.</summary>
public sealed partial class BoxAnnotation : ObservableObject
{
    /// <summary>갤러리 표시용 썸네일(작고 독립적인 비트맵). 저장되지 않으며 화면에 보이는 이미지가 바뀌면 다시 만든다.</summary>
    [ObservableProperty] private BitmapSource? _thumbnail;
    /// <summary>같은 배율 보기에서 너무 커서 칸에 맞게 줄여 보이는 썸네일인지(저장되지 않음).</summary>
    [ObservableProperty] private bool _thumbnailShrunk;

    [ObservableProperty] private double _x;
    [ObservableProperty] private double _y;
    [ObservableProperty] private double _width;
    [ObservableProperty] private double _height;
    /// <summary>클래스 Id. <see cref="Unlabeled"/>(-1) 이면 아직 사람이 판정하지 않은 미확정 박스다.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsUnlabeled))] private int _classId;
    /// <summary>
    /// 규칙이나 모델이 추정한 클래스(-1 = 없음). 화면에는 보여 주지 않고 저장만 한다.
    /// 사람의 판정이 추정에 끌려가지 않게 하면서, 라벨링 뒤에 "사람과 추정이 다른 세포"를 다시 보는 검수에 쓴다.
    /// </summary>
    [ObservableProperty] private int _suggestedClassId = Unlabeled;

    public const int Unlabeled = -1;
    public const string UnlabeledColor = "#FFFFFF";
    public bool IsUnlabeled => ClassId < 0;
    [ObservableProperty] private string _colorHex = "#00FF00";
    /// <summary>모델이 제안한 박스인지(점선 표시). 사람이 확정하면 false.</summary>
    [ObservableProperty] private bool _isPredicted;
    [ObservableProperty] private float _confidence = 1f;
    [ObservableProperty] private bool _isSelected;

    public double CenterX => X + Width / 2;
    public double CenterY => Y + Height / 2;
}
