namespace CellCounting.Models;

/// <summary>라벨 클래스 정의. Id는 YOLO 클래스 인덱스와 동일하게 0부터 연속이어야 한다.</summary>
public sealed class LabelClass
{
    public int Id { get; set; }
    /// <summary>판정 단축키 숫자(Id + 1). 화면 표시용이며 저장하지 않는다.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int KeyNumber => Id + 1;
    public string Name { get; set; } = "";
    /// <summary>#RRGGBB 형식.</summary>
    public string ColorHex { get; set; } = "#00FF00";
    /// <summary>생존율 계산 시 이 클래스를 어떻게 셀지. 기본 live/dead 이외(응집체, 파편)는 None.</summary>
    public ViabilityRole Role { get; set; } = ViabilityRole.None;

    public static List<LabelClass> DefaultTrypanBlue() =>
    [
        new() { Id = 0, Name = "live",    ColorHex = "#2ECC71", Role = ViabilityRole.Live },
        new() { Id = 1, Name = "dead",    ColorHex = "#E74C3C", Role = ViabilityRole.Dead },
        new() { Id = 2, Name = "cluster", ColorHex = "#F1C40F", Role = ViabilityRole.None },
        new() { Id = 3, Name = "debris",  ColorHex = "#95A5A6", Role = ViabilityRole.None },
    ];
}

public enum ViabilityRole { None, Live, Dead }
