namespace CellCounting.Models;

/// <summary>라벨링 프로젝트 파일(project.json)의 루트.</summary>
public sealed class LabelProject
{
    public string Name { get; set; } = "CellCounting";
    public int FormatVersion { get; set; } = 2;
    public List<LabelClass> Classes { get; set; } = LabelClass.DefaultTrypanBlue();
    public List<ImageItem> Images { get; set; } = [];
    public CaptureSettings Capture { get; set; } = new();
    /// <summary>ROI 크롭·배경 보정·후보 박스 설정. FormatVersion 2 부터.</summary>
    public PreprocessSettings Preprocess { get; set; } = new();
    /// <summary>라벨링 탭의 자동 라벨(P)이 쓰는 모델. 추론 탭의 모델과 별개다.</summary>
    public AutoLabelSettings AutoLabel { get; set; } = new();
}

/// <summary>자동 라벨 설정. 프로젝트에 저장된다.</summary>
public sealed partial class AutoLabelSettings : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    /// <summary>검출기 ONNX 경로. 비어 있으면 처음 쓸 때 묻는다.</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private string _detectorPath = "";
    /// <summary>이 신뢰도 이상인 검출만 제안한다.</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private float _confThreshold = 0.25f;
}

/// <summary>촬영/광학 파라미터. 농도(cells/mL) 환산에 사용.</summary>
public sealed class CaptureSettings
{
    /// <summary>정지 프레임(StopFlow) 또는 연속 영상(Continuous). 연속 영상은 추적기 필요.</summary>
    public CaptureMode Mode { get; set; } = CaptureMode.StopFlow;
    public bool Stained { get; set; } = true;
    /// <summary>수동 배율. <see cref="ChannelHeightMicrons"/> 가 0 보다 크고 채널 벽이 검출되면 자동 보정값이 이 값을 대신한다.</summary>
    public double MicronsPerPixel { get; set; } = 0.5;
    /// <summary>
    /// 플로우 셀 채널의 설계 높이(µm, 벽 안쪽 거리). 0 이면 자동 보정 끔.
    /// 검출된 벽 사이 픽셀 거리로 나누면 프레임마다 µm/px 가 나오므로 광학계가 바뀌어도 농도 환산이 맞는다.
    /// </summary>
    public double ChannelHeightMicrons { get; set; } = 0;
    public double ChamberDepthMicrons { get; set; } = 100;
    public double DilutionFactor { get; set; } = 2.0;
}

public enum CaptureMode { StopFlow, Continuous }
