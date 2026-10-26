using System.IO;
using CellCounting.Models;
using CellCounting.Services;
using Xunit;

namespace CellCounting.Tests;

public class ProjectStoreTests
{
    [Fact]
    public void SaveThenLoad_RoundTrips_WithRelativePaths()
    {
        var dir = TestImages.TempDir();
        var img = TestImages.WriteSolidPng(Path.Combine(dir, "data", "a.png"), 64, 48, (200, 200, 200));
        var p = new LabelProject { Name = "t" };
        p.Capture.MicronsPerPixel = 0.42; p.Capture.ChamberDepthMicrons = 80; p.Capture.DilutionFactor = 1;
        var item = new ImageItem { Path = img, Width = 64, Height = 48, SampleId = "run1", Split = "val", IsDone = true };
        item.Boxes.Add(new BoxAnnotation { X = 1.5, Y = 2.5, Width = 10, Height = 12, ClassId = 1, Confidence = 0.9f, IsPredicted = true });
        p.Images.Add(item);
        var file = Path.Combine(dir, "project.json");

        ProjectStore.Save(p, file);
        var json = File.ReadAllText(file);
        Assert.Contains("\"Path\": \"data\\\\a.png\"", json);   // 프로젝트 기준 상대경로
        Assert.Contains("\"Mode\": \"StopFlow\"", json);

        var q = ProjectStore.Load(file);
        Assert.Equal("t", q.Name);
        Assert.Equal(0.42, q.Capture.MicronsPerPixel);
        Assert.Equal(80, q.Capture.ChamberDepthMicrons);
        var it = Assert.Single(q.Images);
        Assert.Equal(Path.GetFullPath(img), it.Path);
        Assert.Equal("run1", it.SampleId); Assert.Equal("val", it.Split); Assert.True(it.IsDone);
        var b = Assert.Single(it.Boxes);
        Assert.Equal(1.5, b.X); Assert.Equal(12, b.Height); Assert.Equal(1, b.ClassId);
        Assert.True(b.IsPredicted); Assert.Equal(0.9f, b.Confidence);
        Assert.Equal("#E74C3C", b.ColorHex);   // dead 색상이 클래스 정의에서 복원됨
    }
}
