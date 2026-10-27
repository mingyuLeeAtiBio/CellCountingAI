using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CellCounting.Models;

/// <summary>이미지 픽셀 좌표계의 바운딩박스 라벨.</summary>
public sealed partial class BoxAnnotation : ObservableObject
{
    /// <summary>갤러리 표시용 썸네일(작고 독립적인 비트맵). 저장되지 않으며 화면에 보이는 이미지가 바뀌면 다시 만든다.</summary>
    [ObservableProperty] private BitmapSource? _thumbnail;

    [ObservableProperty] private double _x;
    [ObservableProperty] private double _y;
    [ObservableProperty] private double _width;
    [ObservableProperty] private double _height;
    [ObservableProperty] private int _classId;
    [ObservableProperty] private string _colorHex = "#00FF00";
    /// <summary>모델이 제안한 박스인지(점선 표시). 사람이 확정하면 false.</summary>
    [ObservableProperty] private bool _isPredicted;
    [ObservableProperty] private float _confidence = 1f;
    [ObservableProperty] private bool _isSelected;

    public double CenterX => X + Width / 2;
    public double CenterY => Y + Height / 2;
}
