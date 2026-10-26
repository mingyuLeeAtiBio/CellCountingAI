namespace CellCounting.Services;

/// <summary>
/// 학습 내보내기와 추론이 공유하는 타일 격자. 이미지가 타일보다 크면 모든 타일이 꽉 찬 크기가 되도록
/// 마지막 타일을 끝에 정렬한다(가장자리 타일을 레터박스로 키우지 않아 학습/추론 스케일이 같다).
/// 이미지가 타일보다 작은 축은 타일 하나가 그 축 전체를 덮는다.
/// </summary>
public static class Tiling
{
    public readonly record struct Tile(int X, int Y, int Width, int Height, int Row, int Col);

    public static List<int> Axis(int length, int tile, double overlap)
    {
        if (length <= tile || tile <= 0) return [0];
        var step = Math.Max(1, (int)Math.Round(tile * (1 - Math.Clamp(overlap, 0, 0.9))));
        var n = (int)Math.Ceiling((double)(length - tile) / step) + 1;
        var list = new List<int>(n);
        for (var i = 0; i < n; i++) list.Add(i == n - 1 ? length - tile : i * step);
        return list;
    }

    public static List<Tile> Grid(int width, int height, int tile, double overlap)
    {
        var xs = Axis(width, tile, overlap); var ys = Axis(height, tile, overlap);
        var tw = Math.Min(tile, width); var th = Math.Min(tile, height);
        var tiles = new List<Tile>(xs.Count * ys.Count);
        for (var r = 0; r < ys.Count; r++)
            for (var c = 0; c < xs.Count; c++)
                tiles.Add(new Tile(xs[c], ys[r], tw, th, r, c));
        return tiles;
    }
}
