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
    /// <summary>
    /// 벽 안쪽에서 추가로 들여오는 여백(px). 벽 그림자가 평탄부에 도달한 지점부터 적용된다.
    /// 실제 샘플(세포 지름 ≈14px)에서 12px 로는 벽 그림자가 가짜 후보로 잡혀 28px 로 올렸다.
    /// </summary>
    [ObservableProperty] private int _roiMarginPx = 28;

    [ObservableProperty] private BackgroundMode _background = BackgroundMode.FlatField;
    /// <summary>SampleMedian 모드에서 중앙값 계산에 쓰는 최대 프레임 수.</summary>
    [ObservableProperty] private int _medianFrames = 15;

    /// <summary>표시 전용 대비 증폭(1 = 원본). 배경 중앙값을 기준으로 편차를 키운다.</summary>
    [ObservableProperty] private double _contrastGain = 2.0;

    /// <summary>후보 박스 검출에 쓰는 예상 세포 지름(px).</summary>
    [ObservableProperty] private int _cellDiameterPx = 20;
    /// <summary>후보 박스 감도. 잡음 수준(MAD)의 몇 배를 넘어야 세포로 보는지. 낮을수록 많이 찾는다.</summary>
    [ObservableProperty] private double _candidateSensitivity = 4.0;

    /// <summary>
    /// 후보 박스 생/사 규칙: 중심의 파랑 비율 B/(R+G) 이 국소 배경보다 이 값 이상 높고,
    /// 동시에 R 채널이 <see cref="DeadRedDrop"/> 이상 떨어지면 dead. 0 이하로 두면 예전 밝기 규칙(어두운 중심 = dead)을 쓴다.
    /// 실제 샘플 측정: 산 세포 −0.08~+0.03, 죽은 세포 +0.06~+0.24 → 중간값 0.04.
    /// </summary>
    [ObservableProperty] private double _deadBlueRatioDelta = 0.04;
    /// <summary>dead 판정에 필요한 중심 R 채널 상대 감소량(0.10 = 배경 대비 10% 어두움). 트리판블루 흡수 피크(≈600nm)가 R 에 가장 크게 나타난다.</summary>
    [ObservableProperty] private double _deadRedDrop = 0.10;

    /// <summary>
    /// YOLO 내보내기 타일 한 변(px). 0 이면 타일링 없이 ROI 전체를 한 장으로 저장한다.
    /// 세포가 13px 정도라 2000px 프레임을 640 으로 축소하면 4px 가 되어 검출이 불가능하므로 원본 해상도 타일로 학습한다.
    /// 추론 타일 크기는 모델 입력 크기를 따르므로 이 값과 학습 imgsz 를 같게 두는 것이 좋다.
    /// </summary>
    [ObservableProperty] private int _tileSizePx = 640;
    /// <summary>타일 겹침 비율(0.2 = 20%). 추론 타일링과 같은 값이다.</summary>
    [ObservableProperty] private double _tileOverlap = 0.2;
    /// <summary>박스가 타일 안에 이 비율 이상 보여야 그 타일의 라벨로 쓴다(겹침 영역의 중복 라벨 허용).</summary>
    [ObservableProperty] private double _tileMinBoxVisible = 0.5;
}
