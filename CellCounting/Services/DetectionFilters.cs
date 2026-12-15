using CellCounting.Models;

namespace CellCounting.Services;

/// <summary>
/// 검출 후처리 규칙. 말이 안 되는 크기의 박스를 버리고,
/// 포함 관계 중복 제거가 어떤 클래스끼리 적용되는지를 정한다.
/// </summary>
public static class DetectionFilters
{
    /// <summary>live/dead 박스의 허용 범위(긴 변 / 기준 크기).</summary>
    public const double CellMinFactor = 0.5, CellMaxFactor = 2.0;
    /// <summary>그 외 클래스(cluster, debris 등)의 허용 범위. 파편은 작고 응집체는 크다.</summary>
    public const double OtherMinFactor = 0.15, OtherMaxFactor = 4.0;
    /// <summary>자동 기준을 쓰려면 프레임에 세포 검출이 최소 이만큼 있어야 한다.</summary>
    public const int MinCellsForAuto = 8;

    public sealed record SizeFilterResult(List<Detection> Kept, double ReferencePx, int Removed, bool Auto);

    /// <summary>
    /// 박스의 긴 변이 기준 크기의 [min, max]배를 벗어나면 버린다. 학습이 덜 된 모델이 배경에 내는 거대한 박스
    /// (안의 세포들과 IoU 가 거의 0 이라 NMS 로는 안 지워짐)를 막는다. NMS 뒤에 적용한다.
    ///
    /// 기준 크기: <paramref name="referencePx"/> 가 0 보다 크면 그 값(세포 박스의 예상 긴 변, px).
    /// 0 이하이면 자동: 이 프레임의 live/dead 박스 긴 변의 중앙값. 배율이나 세포주가 바뀌어도 설정 없이 맞는다.
    /// 세포 검출이 <see cref="MinCellsForAuto"/> 개 미만이면 중앙값을 믿을 수 없으므로 아무것도 버리지 않는다(ReferencePx = 0).
    /// </summary>
    public static SizeFilterResult BySize(IReadOnlyList<Detection> dets, IEnumerable<LabelClass> classes, double referencePx = 0)
    {
        var isCell = classes.ToDictionary(c => c.Id, c => c.Role != ViabilityRole.None);
        static float Side(in Detection d) => Math.Max(d.Width, d.Height);

        var auto = referencePx <= 0;
        if (auto)
        {
            var sides = dets.Where(d => isCell.GetValueOrDefault(d.ClassId, false)).Select(d => (double)Side(d)).OrderBy(v => v).ToList();
            if (sides.Count < MinCellsForAuto) return new SizeFilterResult(dets.ToList(), 0, 0, true);
            referencePx = sides.Count % 2 == 1 ? sides[sides.Count / 2] : 0.5 * (sides[sides.Count / 2 - 1] + sides[sides.Count / 2]);
        }

        var kept = new List<Detection>(dets.Count);
        foreach (var d in dets)
        {
            var side = Side(d);
            var ok = isCell.GetValueOrDefault(d.ClassId, false)
                ? side >= CellMinFactor * referencePx && side <= CellMaxFactor * referencePx
                : side >= OtherMinFactor * referencePx && side <= OtherMaxFactor * referencePx;
            if (ok) kept.Add(d);
        }
        return new SizeFilterResult(kept, referencePx, dets.Count - kept.Count, auto);
    }

    /// <summary>
    /// 포함 관계 그룹: live/dead(세포)는 한 그룹, 나머지 클래스는 각자 별도 그룹.
    /// 응집체 박스가 그 안의 개별 세포 박스를 포함 관계로 지우는 일을 막는다.
    /// </summary>
    public static Func<int, int> ContainmentGroups(IEnumerable<LabelClass> classes)
    {
        var map = classes.ToDictionary(c => c.Id, c => c.Role != ViabilityRole.None ? -1 : c.Id);
        return id => map.GetValueOrDefault(id, id);
    }
}
