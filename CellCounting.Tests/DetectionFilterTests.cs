using CellCounting.Models;
using CellCounting.Services;
using Xunit;

namespace CellCounting.Tests;

public class DetectionFilterTests
{
    private static readonly List<LabelClass> Classes = LabelClass.DefaultTrypanBlue();   // 0 live, 1 dead, 2 cluster, 3 debris
    private static readonly Func<int, int> Groups = DetectionFilters.ContainmentGroups(Classes);

    [Fact]
    public void Nms_Containment_RemovesTightBoxInsideLooseBox_ThatIoUAloneKeeps()
    {
        // 같은 세포: 24px 박스 안에 14px 박스. IoU = 196/576 = 0.34 < 0.5
        var loose = new Detection(100, 100, 124, 124, 0, 0.8f);
        var tight = new Detection(105, 105, 119, 119, 0, 0.6f);
        var other = new Detection(300, 300, 322, 322, 0, 0.7f);

        Assert.Equal(3, OnnxDetector.Nms([loose, tight, other], 0.5f).Count);                       // 예전 동작: 중복이 남는다
        var kept = OnnxDetector.Nms([loose, tight, other], 0.5f, containThr: 0.6f, group: Groups);
        Assert.Equal(2, kept.Count);
        Assert.Contains(loose, kept); Assert.Contains(other, kept);
    }

    [Fact]
    public void Nms_Containment_AppliesAcrossLiveAndDead_ButKeepsHigherScore()
    {
        var dead = new Detection(100, 100, 124, 124, 1, 0.9f);
        var live = new Detection(104, 104, 120, 120, 0, 0.5f);
        var kept = OnnxDetector.Nms([live, dead], 0.5f, 0.6f, group: Groups);
        Assert.Equal(dead, Assert.Single(kept));
    }

    [Fact]
    public void Nms_Containment_RemovesTileEdgeSliceInsideFullBox()
    {
        // 타일 경계에서 잘린 박스(폭 8px)가 이웃 타일의 온전한 박스(22px) 안에 들어간 경우. IoU = 0.36
        var full = new Detection(500, 200, 522, 222, 0, 0.85f);
        var slice = new Detection(504, 200, 512, 222, 0, 0.4f);
        Assert.Equal(full, Assert.Single(OnnxDetector.Nms([slice, full], 0.5f, 0.6f, group: Groups)));
    }

    [Fact]
    public void Nms_Containment_DoesNotMergeTouchingNeighbours()
    {
        // 붙어 있는 두 세포: 서로 4px 겹침 → 겹침/작은 면적 = 0.18
        var a = new Detection(100, 100, 122, 122, 0, 0.8f);
        var b = new Detection(118, 100, 140, 122, 0, 0.7f);
        Assert.Equal(2, OnnxDetector.Nms([a, b], 0.5f, 0.6f, group: Groups).Count);
    }

    [Fact]
    public void Nms_Containment_ClusterDoesNotSwallowCellsInside()
    {
        // 응집체 박스(점수 높음) 안의 개별 세포 박스는 그룹이 달라 포함 관계로 지우지 않는다
        var cluster = new Detection(100, 100, 145, 130, 2, 0.95f);
        var c1 = new Detection(102, 104, 122, 124, 0, 0.6f);
        var c2 = new Detection(124, 104, 144, 124, 1, 0.6f);
        Assert.Equal(3, OnnxDetector.Nms([cluster, c1, c2], 0.5f, 0.6f, group: Groups).Count);
        // 그룹 지정이 없으면(모두 같은 그룹) 지워진다 → 그룹이 필요한 이유
        Assert.Single(OnnxDetector.Nms([cluster, c1, c2], 0.5f, 0.6f));
    }

    [Fact]
    public void Nms_Containment_IgnoresHugeAreaRatio_AndCanBeDisabled()
    {
        // 면적비가 6배를 넘으면 중복이 아니라 다른 물체로 본다(거대한 오검출이 안의 세포를 지우지 않게)
        var huge = new Detection(0, 0, 170, 170, 0, 0.9f);
        var cell = new Detection(50, 50, 72, 72, 0, 0.5f);
        Assert.Equal(2, OnnxDetector.Nms([huge, cell], 0.5f, 0.6f, maxAreaRatio: 6f, group: Groups).Count);

        var loose = new Detection(100, 100, 124, 124, 0, 0.8f);
        var tight = new Detection(105, 105, 119, 119, 0, 0.6f);
        Assert.Equal(2, OnnxDetector.Nms([loose, tight], 0.5f, containThr: 0f).Count);
    }

    private static Detection Box(float x, float side, int cls, float score = 0.8f) => new(x, 0, x + side, side, cls, score);

    [Fact]
    public void BySize_Auto_UsesMedianCellBox_AndDropsGiantFalsePositives()
    {
        // 실제 샘플(2448px, 세포 박스 ≈55px)에서 관찰된 분포: 세포 50~60px, 거대한 live 356px, cluster 340px
        var dets = new List<Detection>();
        for (var i = 0; i < 20; i++) dets.Add(Box(i * 100, 50 + i % 10, i % 5 == 0 ? 1 : 0));
        dets.Add(Box(3000, 356, 0)); dets.Add(Box(4000, 340, 2)); dets.Add(Box(5000, 12, 3)); dets.Add(Box(6000, 120, 2));

        var r = DetectionFilters.BySize(dets, Classes);
        Assert.True(r.Auto);
        Assert.InRange(r.ReferencePx, 50, 60);
        Assert.Equal(2, r.Removed);
        Assert.DoesNotContain(r.Kept, d => d.Width > 300);
        Assert.Equal(20, r.Kept.Count(d => d.ClassId is 0 or 1));   // 진짜 세포는 하나도 잃지 않는다
        Assert.Contains(r.Kept, d => d.ClassId == 3);               // 파편(0.2배) 유지
        Assert.Contains(r.Kept, d => d.ClassId == 2 && d.Width == 120);   // 응집체(약 2배) 유지
    }

    [Fact]
    public void BySize_Auto_TooFewCells_RemovesNothing()
    {
        var dets = new List<Detection> { Box(0, 20, 0), Box(100, 300, 0), Box(500, 22, 1) };
        var r = DetectionFilters.BySize(dets, Classes);
        Assert.Equal(0, r.ReferencePx); Assert.Equal(0, r.Removed); Assert.Equal(3, r.Kept.Count);
    }

    [Fact]
    public void BySize_Manual_UsesGivenReference_PerRole()
    {
        var dets = new List<Detection>
        {
            Box(0, 22, 0), Box(100, 11, 1),        // 유지: 1.1배, 0.55배
            Box(200, 170, 0), Box(400, 6, 1),      // 제거: 8.5배 live, 0.3배 dead
            Box(600, 60, 2), Box(700, 170, 2),     // 응집체 3배 유지, 8.5배 제거
            Box(900, 6, 3),                        // 파편은 작아도 유지
        };
        var r = DetectionFilters.BySize(dets, Classes, referencePx: 20);
        Assert.False(r.Auto);
        Assert.Equal(3, r.Removed);
        Assert.Equal([22f, 11f, 60f, 6f], r.Kept.Select(d => d.Width).ToArray());
    }
}
