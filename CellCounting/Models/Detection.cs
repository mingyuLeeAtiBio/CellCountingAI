namespace CellCounting.Models;

/// <summary>추론 결과 박스(이미지 픽셀 좌표, x1y1x2y2).</summary>
public readonly record struct Detection(float X1, float Y1, float X2, float Y2, int ClassId, float Score)
{
    public float Width => X2 - X1;
    public float Height => Y2 - Y1;
    public float Area => Math.Max(0, Width) * Math.Max(0, Height);

    public float IoU(in Detection o)
    {
        var ix = Math.Max(0, Math.Min(X2, o.X2) - Math.Max(X1, o.X1));
        var iy = Math.Max(0, Math.Min(Y2, o.Y2) - Math.Max(Y1, o.Y1));
        var inter = ix * iy;
        var union = Area + o.Area - inter;
        return union <= 0 ? 0 : inter / union;
    }
}

public sealed class CountResult
{
    public int Live { get; init; }
    public int Dead { get; init; }
    public int Other { get; init; }
    public int Total => Live + Dead;
    public double Viability => Total == 0 ? 0 : (double)Live / Total;
    /// <summary>cells/mL. 프레임 부피가 0이면 NaN.</summary>
    public double ConcentrationPerMl { get; init; } = double.NaN;
}
