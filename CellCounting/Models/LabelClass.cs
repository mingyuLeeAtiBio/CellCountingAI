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
    /// <summary>박스 선 모양. 색과 함께 써서 색을 구분하기 어려운 사람도 클래스를 알아볼 수 있게 한다.</summary>
    public LineStyle Line { get; set; } = LineStyle.Solid;
    /// <summary>생존율 계산 시 이 클래스를 어떻게 셀지. 기본 live/dead 이외(응집체, 파편)는 None.</summary>
    public ViabilityRole Role { get; set; } = ViabilityRole.None;

    public static List<LabelClass> DefaultTrypanBlue() =>
    [
        new() { Id = 0, Name = "live",    ColorHex = "#0B7A75", Line = LineStyle.Solid,  Role = ViabilityRole.Live },
        new() { Id = 1, Name = "dead",    ColorHex = "#B93A07", Line = LineStyle.Dashed, Role = ViabilityRole.Dead },
        new() { Id = 2, Name = "cluster", ColorHex = "#8A7400", Line = LineStyle.Solid,  Role = ViabilityRole.None },
        new() { Id = 3, Name = "debris",  ColorHex = "#556270", Line = LineStyle.Dotted, Role = ViabilityRole.None },
    ];

    /// <summary>예전 기본 색(초록/빨강/노랑/회색)으로 저장된 프로젝트를 새 기본 색과 선 모양으로 바꾼다. 사용자가 직접 고친 색은 건드리지 않는다.</summary>
    public static void UpgradePalette(IEnumerable<LabelClass> classes)
    {
        foreach (var c in classes)
        {
            (string Color, LineStyle Line)? to = c.ColorHex.ToUpperInvariant() switch
            {
                "#2ECC71" => ("#0B7A75", LineStyle.Solid),
                "#E74C3C" => ("#B93A07", LineStyle.Dashed),
                "#F1C40F" => ("#8A7400", LineStyle.Solid),
                "#95A5A6" => ("#556270", LineStyle.Dotted),
                _ => null,
            };
            if (to is { } t) { c.ColorHex = t.Color; c.Line = t.Line; }
        }
    }
}

public enum ViabilityRole { None, Live, Dead }

public enum LineStyle { Solid, Dashed, Dotted }
