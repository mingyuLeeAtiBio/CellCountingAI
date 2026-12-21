using System.IO;
using CellCounting.Models;
using CellCounting.Services;
using Xunit;

namespace CellCounting.Tests;

public class YoloExporterTests
{
    private static LabelProject MakeProject(string dir, int samples, int framesPerSample)
    {
        var p = new LabelProject();
        for (var s = 0; s < samples; s++)
        {
            for (var f = 0; f < framesPerSample; f++)
            {
                var path = TestImages.WriteSolidPng(Path.Combine(dir, $"s{s}", $"f{f}.png"), 200, 100, (180, 180, 190));
                var item = new ImageItem { Path = path, Width = 200, Height = 100, SampleId = $"s{s}" };
                item.Boxes.Add(new BoxAnnotation { X = 10, Y = 20, Width = 20, Height = 10, ClassId = 0 });
                item.Boxes.Add(new BoxAnnotation { X = 100, Y = 50, Width = 20, Height = 20, ClassId = 1 });
                item.Boxes.Add(new BoxAnnotation { X = 0, Y = 0, Width = 5, Height = 5, ClassId = 0, IsPredicted = true }); // 제외되어야 함
                p.Images.Add(item);
            }
        }
        return p;
    }

    [Fact]
    public void Export_SplitsBySample_AndWritesNormalizedLabels()
    {
        var dir = TestImages.TempDir();
        var p = MakeProject(dir, samples: 5, framesPerSample: 3);
        var outDir = Path.Combine(dir, "yolo");

        var s = YoloExporter.Export(p, outDir, valFraction: 0.2);

        Assert.True(s.SplitBySample);
        Assert.Equal(15, s.TrainImages + s.ValImages);
        Assert.Equal(3, s.ValImages);                      // 샘플 1개(20%) × 3프레임
        Assert.Equal(2 * 15, s.TrainBoxes + s.ValBoxes);   // 예측(점선) 박스는 제외

        // 같은 샘플의 프레임은 모두 같은 split 에 있어야 한다
        foreach (var g in p.Images.GroupBy(i => i.SampleId))
            Assert.Single(g.Select(i => i.Split).Distinct());

        var anyLabel = Directory.GetFiles(Path.Combine(outDir, "labels", "train"), "*.txt").First();
        var lines = File.ReadAllLines(anyLabel);
        Assert.Equal(2, lines.Length);
        Assert.Equal("0 0.100000 0.250000 0.100000 0.100000", lines[0]);   // cx=20/200, cy=25/100, w=20/200, h=10/100
        Assert.Equal("1 0.550000 0.600000 0.100000 0.200000", lines[1]);

        var yaml = File.ReadAllText(s.DataYaml);
        Assert.Contains("train: images/train", yaml);
        Assert.Contains("  0: live", yaml);
        Assert.Contains("  1: dead", yaml);
        Assert.True(File.Exists(Path.Combine(outDir, "images", "train", Path.GetFileNameWithoutExtension(anyLabel) + ".png")));
    }

    [Fact]
    public void Export_WithoutSampleIds_FallsBackToImageSplit()
    {
        var dir = TestImages.TempDir();
        var p = MakeProject(dir, samples: 1, framesPerSample: 10);
        foreach (var i in p.Images) i.SampleId = "";

        var s = YoloExporter.Export(p, Path.Combine(dir, "yolo"), valFraction: 0.2);

        Assert.False(s.SplitBySample);
        Assert.Equal(2, s.ValImages);
        Assert.Equal(8, s.TrainImages);
    }

    [Fact]
    public void Export_DuplicateFileNames_AreDisambiguated()
    {
        var dir = TestImages.TempDir();
        var p = MakeProject(dir, samples: 3, framesPerSample: 1);   // 모두 f0.png
        var outDir = Path.Combine(dir, "yolo");

        YoloExporter.Export(p, outDir, 0.2);

        Assert.Equal(3, Directory.GetFiles(Path.Combine(outDir, "images"), "*", SearchOption.AllDirectories).Length);
        Assert.Equal(3, Directory.GetFiles(Path.Combine(outDir, "labels"), "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public void Export_LeavesOutClassesWithoutLabels_AndRenumbers()
    {
        var dir = TestImages.TempDir();
        var p = MakeProject(dir, samples: 2, framesPerSample: 1);
        var ids = p.Classes.OrderBy(c => c.Id).Select(c => c.Id).ToList();
        Assert.True(ids.Count >= 4);
        foreach (var b in p.Images.SelectMany(i => i.Boxes)) b.ClassId = b.ClassId == 0 ? ids[1] : ids[3];   // dead, debris 만 사용
        var outDir = Path.Combine(dir, "yolo");

        var s = YoloExporter.Export(p, outDir, 0.5);

        var names = p.Classes.OrderBy(c => c.Id).Select(c => c.Name).ToList();
        var yaml = File.ReadAllText(s.DataYaml);
        Assert.Contains($"  0: {names[1]}\n", yaml);
        Assert.Contains($"  1: {names[3]}\n", yaml);
        Assert.DoesNotContain("  2:", yaml);
        Assert.Equal(new[] { names[0], names[2] }, s.SkippedClasses);
        var classIds = Directory.GetFiles(Path.Combine(outDir, "labels"), "*.txt", SearchOption.AllDirectories)
            .SelectMany(File.ReadAllLines).Select(l => l.Split(' ')[0]).Distinct().OrderBy(x => x).ToList();
        Assert.Equal(new[] { "0", "1" }, classIds);
    }

    [Fact]
    public void ClassRemap_MapsModelNamesBackToProjectClasses()
    {
        var classes = new LabelProject().Classes.OrderBy(c => c.Id).ToList();
        var names = OnnxDetector.ParseNames($"{{0: '{classes[1].Name}', 1: '{classes[3].Name.ToUpperInvariant()}'}}");
        Assert.Equal(2, names!.Count);

        Assert.Equal(new[] { classes[1].Id, classes[3].Id }, OnnxDetector.BuildClassRemap(names, classes));
        Assert.Null(OnnxDetector.BuildClassRemap(null, classes));
        // 프로젝트에 없는 이름: 같은 번호가 비어 있으면 그 번호, 이미 다른 이름이 차지했으면 버린다
        Assert.Equal(0, classes[0].Id);
        Assert.Equal(new[] { 0, 1 }, OnnxDetector.BuildClassRemap(["zzz", "yyy"], classes));
        Assert.Equal(new[] { -1, 0 }, OnnxDetector.BuildClassRemap(["zzz", classes[0].Name], classes));
    }

    [Fact]
    public void Export_NoLabels_Throws()
    {
        var p = new LabelProject();
        Assert.Throws<InvalidOperationException>(() => YoloExporter.Export(p, TestImages.TempDir(), 0.2));
    }
}
