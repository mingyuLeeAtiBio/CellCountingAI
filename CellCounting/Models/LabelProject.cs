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
}

/// <summary>촬영/광학 파라미터. 농도(cells/mL) 환산에 사용.</summary>
public sealed class CaptureSettings
{
    /// <summary>정지 프레임(StopFlow) 또는 연속 영상(Continuous). 연속 영상은 추적기 필요.</summary>
    public CaptureMode Mode { get; set; } = CaptureMode.StopFlow;
    public bool Stained { get; set; } = true;
    public double MicronsPerPixel { get; set; } = 0.5;
    public double ChamberDepthMicrons { get; set; } = 100;
    public double DilutionFactor { get; set; } = 2.0;
}

public enum CaptureMode { StopFlow, Continuous }
