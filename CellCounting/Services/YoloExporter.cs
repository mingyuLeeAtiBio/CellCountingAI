using System.Globalization;
using System.IO;
using System.Text;
using CellCounting.Models;

namespace CellCounting.Services;

/// <summary>
/// 프로젝트를 Ultralytics YOLO 데이터셋 형식으로 내보낸다.
///   out/images/{train,val}/*.png, out/labels/{train,val}/*.txt, out/data.yaml
/// 분할은 샘플(SampleId) 단위로 수행해 데이터 누수를 막는다.
/// </summary>
public static class YoloExporter
{
    public sealed record ExportSummary(int TrainImages, int ValImages, int TrainBoxes, int ValBoxes, string DataYaml, bool SplitBySample);

    public static ExportSummary Export(LabelProject project, string outDir, double valFraction, int seed = 42, bool predictedAsLabels = false)
    {
        var images = project.Images.Where(i => i.Boxes.Count > 0 || i.IsDone).ToList();
        if (images.Count == 0) throw new InvalidOperationException("내보낼 라벨이 없습니다. 박스를 그리거나 이미지를 '완료'로 표시하세요.");

        AssignSplits(images, valFraction, seed, out var bySample);

        foreach (var split in new[] { "train", "val" })
        {
            Directory.CreateDirectory(Path.Combine(outDir, "images", split));
            Directory.CreateDirectory(Path.Combine(outDir, "labels", split));
        }

        int trainImg = 0, valImg = 0, trainBox = 0, valBox = 0;
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var img in images)
        {
            var split = img.Split == "val" ? "val" : "train";
            var stem = Path.GetFileNameWithoutExtension(img.Path);
            var name = stem; var k = 1;
            while (!usedNames.Add(name)) name = $"{stem}_{k++}";
            var ext = Path.GetExtension(img.Path);

            var dst = Path.Combine(outDir, "images", split, name + ext);
            File.Copy(img.Path, dst, overwrite: true);

            var sb = new StringBuilder();
            foreach (var b in img.Boxes)
            {
                if (b.IsPredicted && !predictedAsLabels) continue;
                if (img.Width <= 0 || img.Height <= 0) continue;
                var cx = Math.Clamp(b.CenterX / img.Width, 0, 1);
                var cy = Math.Clamp(b.CenterY / img.Height, 0, 1);
                var w = Math.Clamp(b.Width / img.Width, 0, 1);
                var h = Math.Clamp(b.Height / img.Height, 0, 1);
                sb.Append(CultureInfo.InvariantCulture, $"{b.ClassId} {cx:F6} {cy:F6} {w:F6} {h:F6}\n");
                if (split == "val") valBox++; else trainBox++;
            }
            File.WriteAllText(Path.Combine(outDir, "labels", split, name + ".txt"), sb.ToString());
            if (split == "val") valImg++; else trainImg++;
        }

        var yaml = new StringBuilder();
        yaml.Append("path: ").Append(Path.GetFullPath(outDir).Replace('\\', '/')).Append('\n');
        yaml.Append("train: images/train\nval: images/val\n");
        yaml.Append("names:\n");
        foreach (var c in project.Classes.OrderBy(c => c.Id))
            yaml.Append("  ").Append(c.Id).Append(": ").Append(c.Name).Append('\n');
        var yamlPath = Path.Combine(outDir, "data.yaml");
        File.WriteAllText(yamlPath, yaml.ToString());

        return new ExportSummary(trainImg, valImg, trainBox, valBox, yamlPath, bySample);
    }

    /// <summary>Split 이 비어 있는 이미지에 샘플 단위로 train/val 을 배정한다. 이미 지정된 값은 유지.</summary>
    public static void AssignSplits(IList<ImageItem> images, double valFraction, int seed, out bool splitBySample)
    {
        var unassigned = images.Where(i => string.IsNullOrEmpty(i.Split)).ToList();
        var rng = new Random(seed);
        var sampleIds = unassigned.Select(i => i.SampleId).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
        splitBySample = sampleIds.Count >= 2;

        if (splitBySample)
        {
            var shuffled = sampleIds.OrderBy(_ => rng.Next()).ToList();
            var nVal = Math.Max(1, (int)Math.Round(shuffled.Count * valFraction));
            var valSet = shuffled.Take(nVal).ToHashSet();
            foreach (var i in unassigned)
                i.Split = valSet.Contains(i.SampleId) ? "val" : "train";
        }
        else
        {
            // 샘플 정보가 없으면 이미지 단위 분할(누수 가능성 있음, UI에서 경고)
            var shuffled = unassigned.OrderBy(_ => rng.Next()).ToList();
            var nVal = Math.Max(unassigned.Count > 1 ? 1 : 0, (int)Math.Round(shuffled.Count * valFraction));
            for (var k = 0; k < shuffled.Count; k++) shuffled[k].Split = k < nVal ? "val" : "train";
        }
    }
}
