using CommunityToolkit.Mvvm.ComponentModel;

namespace CellCounting.Models;

/// <summary>이미지 픽셀 단위 사각형(정수). ROI 저장용.</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public static PixelRect Full(int w, int h) => new(0, 0, w, h);
    public override string ToString() => $"({X},{Y}) {Width}×{Height}";
}

public enum BackgroundMode
{
    /// <summary>보정 없음.</summary>
    None,
    /// <summary>이미지 한 장에서 저해상도 배경을 추정해 나눈다(플랫필드).</summary>
    FlatField,
    /// <summary>같은 샘플의 여러 프레임 중앙값을 배경으로 쓴다. 정지 프레임(StopFlow)이라 프레임마다 세포 위치가 달라 배경만 남는다.</summary>
    SampleMedian,
}

/// <summary>
/// 라벨링·내보내기·추론이 공유하는 전처리 설정. 프로젝트에 저장된다.
/// <see cref="Enabled"/> 가 꺼지면 ROI 크롭과 배경 보정이 모두 적용되지 않는다.
/// <see cref="ContrastGain"/> 은 라벨링 화면 표시 전용이며 학습/추론 이미지에는 적용되지 않는다.
/// </summary>
public sealed partial class PreprocessSettings : ObservableObject
{
    [ObservableProperty] private bool _enabled = true;

    /// <summary>플로우 셀 채널 벽(어두운 두 줄)을 찾아 그 안쪽만 사용한다.</summary>
    [ObservableProperty] private bool _autoRoi = true;
    /// <summary>벽 안쪽에서 추가로 들여오는 여백(px). 벽 바로 옆의 잘린 세포를 피한다.</summary>
    [ObservableProperty] private int _roiMarginPx = 12;

    [ObservableProperty] private BackgroundMode _background = BackgroundMode.FlatField;
    /// <summary>SampleMedian 모드에서 중앙값 계산에 쓰는 최대 프레임 수.</summary>
    [ObservableProperty] private int _medianFrames = 15;

    /// <summary>표시 전용 대비 증폭(1 = 원본). 배경 중앙값을 기준으로 편차를 키운다.</summary>
    [ObservableProperty] private double _contrastGain = 2.0;

    /// <summary>후보 박스 검출에 쓰는 예상 세포 지름(px).</summary>
    [ObservableProperty] private int _cellDiameterPx = 20;
    /// <summary>후보 박스 감도. 잡음 수준(MAD)의 몇 배를 넘어야 세포로 보는지. 낮을수록 많이 찾는다.</summary>
    [ObservableProperty] private double _candidateSensitivity = 4.0;
}
