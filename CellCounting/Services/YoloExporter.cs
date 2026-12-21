using System.Globalization;
using System.IO;
using System.Text;
using CellCounting.Models;

namespace CellCounting.Services;

/// <summary>
/// 프로젝트를 Ultralytics YOLO 데이터셋 형식으로 내보낸다.
///   out/images/{train,val}/*.png, out/labels/{train,val}/*.txt, out/data.yaml
/// 분할은 샘플(SampleId) 단위로 수행해 데이터 누수를 막는다.
/// 타일 옵션을 주면 ROI 를 원본 해상도 타일로 잘라 저장한다(세포가 작아 프레임 축소 학습이 불가능하기 때문).
/// </summary>
public static class YoloExporter
{
    public sealed record ExportSummary(int TrainImages, int ValImages, int TrainBoxes, int ValBoxes, string DataYaml, bool SplitBySample,
        int TileSize = 0, int SourceImages = 0, bool SplitByTile = false, IReadOnlyList<string>? SkippedClasses = null);

    /// <summary>
    /// 이미지별 전처리 결과. <see cref="Pixels"/> 가 null 이면 원본 파일을 그대로 쓰고(타일링 시에는 읽어서 자른다),
    /// 아니면 PNG 로 저장하며 박스는 <see cref="Roi"/> 기준 좌표로 옮기고 ROI 밖은 잘라낸다.
    /// </summary>
    public sealed record ExportImage(ImageUtils.RgbBuffer? Pixels, PixelRect Roi);

    /// <summary>타일 한 변(px), 겹침 비율, 박스가 타일에 보여야 하는 최소 면적 비율.</summary>
    public sealed record TileOptions(int Size, double Overlap = 0.2, double MinVisible = 0.5);

    public static ExportSummary Export(LabelProject project, string outDir, double valFraction, int seed = 42, bool predictedAsLabels = false,
        Func<ImageItem, ExportImage>? transform = null, TileOptions? tiles = null)
    {
        var images = project.Images.Where(i => i.Boxes.Count > 0 || i.IsDone).ToList();
        if (images.Count == 0) throw new InvalidOperationException("내보낼 라벨이 없습니다. 박스를 그리거나 이미지를 '완료'로 표시하세요.");

        AssignSplits(images, valFraction, seed, out var bySample);
        // 라벨이 하나도 없는 클래스는 data.yaml 에 넣지 않는다. 넣으면 모델이 배운 적 없는 클래스를 높은 점수로 내놓는 일이 있다.
        // 남은 클래스는 Id 순서대로 0 부터 다시 번호를 매기고, 측정할 때 모델의 클래스 이름으로 프로젝트 클래스에 되돌린다(OnnxDetector.BuildClassRemap).
        var usedIds = images.SelectMany(i => i.Boxes)
            .Where(b => !b.IsUnlabeled && (predictedAsLabels || !b.IsPredicted)).Select(b => b.ClassId).ToHashSet();
        var ordered = project.Classes.OrderBy(c => c.Id).ToList();
        var kept = usedIds.Count == 0 ? ordered : ordered.Where(c => usedIds.Contains(c.Id)).ToList();
        var newId = kept.Select((c, i) => (c.Id, i)).ToDictionary(t => t.Id, t => t.i);
        var skipped = ordered.Where(c => !newId.ContainsKey(c.Id)).Select(c => c.Name).ToList();
        // 원본이 한 장뿐이면 이미지 단위로는 나눌 수 없다. 검증 폴더가 비면 학습이 시작되지 않으므로 타일 일부를 검증용으로 뗀다
        var splitTiles = images.Count == 1;
        var tilesSplit = false;
        var sources = project.Images.Select(i => Path.GetFullPath(i.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);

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

            var tr = transform?.Invoke(img);
            var roi = tr?.Roi ?? PixelRect.Full(img.Width, img.Height);
            var pixels = tr?.Pixels;
            if (pixels != null) roi = new PixelRect(roi.X, roi.Y, pixels.Width, pixels.Height);
            if (roi.IsEmpty) continue;

            // ROI 좌표계의 라벨 박스
            var boxes = new List<(int cls, double x, double y, double w, double h)>();
            foreach (var b in img.Boxes)
            {
                if (b.IsUnlabeled) continue;                                  // 미확정 박스는 클래스가 없으므로 절대 내보내지 않는다
                if (b.IsPredicted && !predictedAsLabels) continue;
                if (!newId.TryGetValue(b.ClassId, out var cls)) continue;                // 프로젝트에 없는 클래스 번호
                if (PreprocessPipeline.ToRoi(b.X, b.Y, b.Width, b.Height, roi) is { } rb) boxes.Add((cls, rb.X, rb.Y, rb.W, rb.H));
            }

            var useTiles = tiles is { Size: > 0 } && (roi.Width > tiles.Size || roi.Height > tiles.Size);
            if (!useTiles)
            {
                RemoveOtherSplit(outDir, split, name, pixels != null ? ".png" : ext, sources);
                if (pixels != null) ImageUtils.SavePng(pixels, Path.Combine(outDir, "images", split, name + ".png"));
                else File.Copy(img.Path, Path.Combine(outDir, "images", split, name + ext), overwrite: true);
                var n = WriteLabels(Path.Combine(outDir, "labels", split, name + ".txt"), boxes, 0, 0, roi.Width, roi.Height, 0);
                if (split == "val") { valImg++; valBox += n; } else { trainImg++; trainBox += n; }
                continue;
            }

            // 타일링: 픽셀이 없으면 원본을 읽어 ROI 로 자른다
            if (pixels is null)
            {
                var raw = ImageUtils.ToBgr24(ImageUtils.LoadBitmap(img.Path));
                pixels = ImageUtils.Crop(raw, roi.X, roi.Y, roi.Width, roi.Height);
            }
            var grid = Tiling.Grid(pixels.Width, pixels.Height, tiles!.Size, tiles.Overlap);
            var valTiles = new HashSet<Tiling.Tile>();
            if (splitTiles && grid.Count >= 2)
            {
                // 오른쪽 끝 열부터 이어진 타일을 고른다. 흩어 놓으면 학습 타일과 겹치는 부분이 더 많아진다
                var nVal = Math.Clamp((int)Math.Round(grid.Count * valFraction), 1, grid.Count - 1);
                valTiles = grid.OrderByDescending(t => t.Col).ThenByDescending(t => t.Row).Take(nVal).ToHashSet();
                tilesSplit = true;
            }
            foreach (var t in grid)
            {
                if (tilesSplit) split = valTiles.Contains(t) ? "val" : "train";
                var tileName = $"{name}_r{t.Row}c{t.Col}";
                RemoveOtherSplit(outDir, split, tileName, ".png", sources);
                ImageUtils.SavePng(ImageUtils.Crop(pixels, t.X, t.Y, t.Width, t.Height), Path.Combine(outDir, "images", split, tileName + ".png"));
                var n = WriteLabels(Path.Combine(outDir, "labels", split, tileName + ".txt"), boxes, t.X, t.Y, t.Width, t.Height, tiles.MinVisible);
                if (split == "val") { valImg++; valBox += n; } else { trainImg++; trainBox += n; }
            }
        }

        var yaml = new StringBuilder();
        yaml.Append("path: ").Append(Path.GetFullPath(outDir).Replace('\\', '/')).Append('\n');
        yaml.Append("train: images/train\nval: images/val\n");
        yaml.Append("names:\n");
        for (var i = 0; i < kept.Count; i++)
            yaml.Append("  ").Append(i).Append(": ").Append(kept[i].Name).Append('\n');
        var yamlPath = Path.Combine(outDir, "data.yaml");
        File.WriteAllText(yamlPath, yaml.ToString());

        return new ExportSummary(trainImg, valImg, trainBox, valBox, yamlPath, bySample, tiles?.Size ?? 0, images.Count, tilesSplit, skipped);
    }

    /// <summary>같은 폴더에 다시 내보낼 때, 예전에 반대쪽 분할로 저장한 같은 이름의 파일을 지운다(같은 이미지가 train 과 val 양쪽에 남지 않게).</summary>
    private static void RemoveOtherSplit(string outDir, string split, string name, string ext, HashSet<string> sources)
    {
        var other = split == "val" ? "train" : "val";
        var image = Path.GetFullPath(Path.Combine(outDir, "images", other, name + ext));
        if (sources.Contains(image)) return;   // 원본 이미지 자체가 이 폴더에 있으면 건드리지 않는다
        File.Delete(image);
        File.Delete(Path.Combine(outDir, "labels", other, name + ".txt"));
    }

    /// <summary>
    /// 창(tx,ty,tw,th) 안에 보이는 박스를 창 기준 정규화 좌표로 기록한다. 창 밖으로 나간 부분은 잘라내고,
    /// 원래 면적의 minVisible 미만만 보이면 제외한다(타일 경계에서 반쯤 잘린 세포는 겹치는 이웃 타일이 맡는다).
    /// </summary>
    private static int WriteLabels(string path, List<(int cls, double x, double y, double w, double h)> boxes,
        int tx, int ty, int tw, int th, double minVisible)
    {
        var sb = new StringBuilder(); var n = 0;
        foreach (var (cls, x, y, w, h) in boxes)
        {
            var x1 = Math.Max(x, tx); var y1 = Math.Max(y, ty);
            var x2 = Math.Min(x + w, tx + tw); var y2 = Math.Min(y + h, ty + th);
            if (x2 - x1 < 1 || y2 - y1 < 1) continue;
            if (minVisible > 0 && (x2 - x1) * (y2 - y1) < minVisible * w * h) continue;
            var cx = Math.Clamp(((x1 + x2) / 2 - tx) / tw, 0, 1);
            var cy = Math.Clamp(((y1 + y2) / 2 - ty) / th, 0, 1);
            var bw = Math.Clamp((x2 - x1) / tw, 0, 1);
            var bh = Math.Clamp((y2 - y1) / th, 0, 1);
            sb.Append(CultureInfo.InvariantCulture, $"{cls} {cx:F6} {cy:F6} {bw:F6} {bh:F6}\n");
            n++;
        }
        File.WriteAllText(path, sb.ToString());
        return n;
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

        // 한 장씩 추가하며 내보내면 모두 train 으로 굳을 수 있다. 검증용이 하나도 없으면 학습할 수 없으므로 전체를 다시 나눈다
        if (images.Count > 1 && images.All(i => i.Split != "val"))
        {
            foreach (var i in images) i.Split = "";
            AssignSplits(images, valFraction, seed, out splitBySample);
        }
    }
}
