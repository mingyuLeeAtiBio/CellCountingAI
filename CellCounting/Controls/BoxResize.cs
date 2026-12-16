using System.Windows;

namespace CellCounting.Controls;

[Flags]
public enum ResizeEdges { None = 0, Left = 1, Top = 2, Right = 4, Bottom = 8 }

/// <summary>박스 크기 조절의 기하 계산(화면과 무관).</summary>
public static class BoxResize
{
    /// <summary>점이 박스의 어느 변 위인지. 바깥쪽은 tol 까지, 안쪽은 작은 박스에서도 가운데가 남도록 변 길이의 1/4 까지만 본다.</summary>
    public static ResizeEdges HitEdges(Rect box, Point p, double tol)
    {
        if (p.X < box.Left - tol || p.X > box.Right + tol || p.Y < box.Top - tol || p.Y > box.Bottom + tol) return ResizeEdges.None;
        var inX = Math.Min(tol, box.Width / 4); var inY = Math.Min(tol, box.Height / 4);
        var e = ResizeEdges.None;
        if (p.X <= box.Left + inX) e |= ResizeEdges.Left; else if (p.X >= box.Right - inX) e |= ResizeEdges.Right;
        if (p.Y <= box.Top + inY) e |= ResizeEdges.Top; else if (p.Y >= box.Bottom - inY) e |= ResizeEdges.Bottom;
        return e;
    }

    /// <summary>잡은 변만 delta 만큼 옮긴다. 옮긴 변은 정수 픽셀에 맞추고, 이미지 밖이나 min 보다 작은 크기로는 가지 않는다.</summary>
    public static Rect Drag(Rect from, ResizeEdges edges, Vector delta, Rect bounds, double min)
    {
        double x1 = from.Left, y1 = from.Top, x2 = from.Right, y2 = from.Bottom;
        var dx = Math.Round(delta.X); var dy = Math.Round(delta.Y);
        if (dx != 0)
        {
            if (edges.HasFlag(ResizeEdges.Left)) x1 = Math.Min(Math.Max(Math.Round(x1 + dx), bounds.Left), x2 - min);
            if (edges.HasFlag(ResizeEdges.Right)) x2 = Math.Max(Math.Min(Math.Round(x2 + dx), bounds.Right), x1 + min);
        }
        if (dy != 0)
        {
            if (edges.HasFlag(ResizeEdges.Top)) y1 = Math.Min(Math.Max(Math.Round(y1 + dy), bounds.Top), y2 - min);
            if (edges.HasFlag(ResizeEdges.Bottom)) y2 = Math.Max(Math.Min(Math.Round(y2 + dy), bounds.Bottom), y1 + min);
        }
        return new Rect(x1, y1, x2 - x1, y2 - y1);
    }
}
