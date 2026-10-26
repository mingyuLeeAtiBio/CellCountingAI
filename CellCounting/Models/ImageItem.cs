using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CellCounting.Models;

/// <summary>라벨링 대상 이미지 한 장.</summary>
public sealed partial class ImageItem : ObservableObject
{
    public string Path { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }

    /// <summary>
    /// 샘플(런) 식별자. train/val 분할은 이미지가 아니라 샘플 단위로 수행한다.
    /// 같은 샘플의 프레임이 train/val 에 섞이면 성능이 과대평가되기 때문이다.
    /// </summary>
    [ObservableProperty] private string _sampleId = "";

    /// <summary>"train" | "val" | "" (미지정 → 내보내기 시 자동 분할)</summary>
    [ObservableProperty] private string _split = "";

    [ObservableProperty] private bool _isDone;

    /// <summary>
    /// 채널 ROI(원본 픽셀 좌표). null 이면 아직 검출하지 않았다는 뜻으로, 전처리가 켜져 있으면 열 때 자동 검출된다.
    /// 박스 좌표는 항상 원본 이미지 기준이므로 ROI 가 바뀌어도 라벨은 그대로다.
    /// </summary>
    [ObservableProperty] private PixelRect? _roi;

    public ObservableCollection<BoxAnnotation> Boxes { get; set; } = [];

    public string FileName => System.IO.Path.GetFileName(Path);
    public int BoxCount => Boxes.Count;
}
