using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CellCounting.Models;

namespace CellCounting.Services;

/// <summary>project.json 읽기/쓰기. 이미지 경로는 프로젝트 파일 기준 상대경로로 저장한다.</summary>
public static class ProjectStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private sealed class BoxDto
    {
        public double X { get; set; } public double Y { get; set; }
        public double W { get; set; } public double H { get; set; }
        /// <summary>클래스 Id. -1 = 미확정.</summary>
        public int C { get; set; }
        /// <summary>규칙/모델의 추정 클래스(-1 = 없음).</summary>
        public int Sug { get; set; } = -1;
        public bool Pred { get; set; }
        public float Conf { get; set; } = 1f;
    }
    private sealed class ImageDto
    {
        public string Path { get; set; } = "";
        public int Width { get; set; } public int Height { get; set; }
        public string SampleId { get; set; } = "";
        public string Split { get; set; } = "";
        public bool IsDone { get; set; }
        /// <summary>[x, y, w, h] 원본 픽셀 좌표. null 이면 미검출.</summary>
        public int[]? Roi { get; set; }
        public List<BoxDto> Boxes { get; set; } = [];
    }
    private sealed class ProjectDto
    {
        public string Name { get; set; } = "";
        public int FormatVersion { get; set; } = 1;
        public List<LabelClass> Classes { get; set; } = [];
        public CaptureSettings Capture { get; set; } = new();
        public PreprocessSettings Preprocess { get; set; } = new();
        /// <summary>모델 경로도 이미지처럼 프로젝트 파일 기준 상대경로로 저장한다.</summary>
        public AutoLabelSettings AutoLabel { get; set; } = new();
        public List<ImageDto> Images { get; set; } = [];
    }

    public static void Save(LabelProject p, string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var dto = new ProjectDto
        {
            Name = p.Name, FormatVersion = p.FormatVersion, Classes = p.Classes, Capture = p.Capture, Preprocess = p.Preprocess,
            AutoLabel = new AutoLabelSettings
            {
                DetectorPath = string.IsNullOrWhiteSpace(p.AutoLabel.DetectorPath) ? "" : Path.GetRelativePath(dir, p.AutoLabel.DetectorPath),
                ConfThreshold = p.AutoLabel.ConfThreshold,
            },
            Images = p.Images.Select(i => new ImageDto
            {
                Path = Path.GetRelativePath(dir, i.Path), Width = i.Width, Height = i.Height,
                SampleId = i.SampleId, Split = i.Split, IsDone = i.IsDone,
                Roi = i.Roi is { } r ? [r.X, r.Y, r.Width, r.Height] : null,
                Boxes = i.Boxes.Select(b => new BoxDto { X = b.X, Y = b.Y, W = b.Width, H = b.Height, C = b.ClassId, Sug = b.SuggestedClassId, Pred = b.IsPredicted, Conf = b.Confidence }).ToList(),
            }).ToList(),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(dto, Options));
    }

    public static LabelProject Load(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var dto = JsonSerializer.Deserialize<ProjectDto>(File.ReadAllText(path), Options)
                  ?? throw new InvalidDataException("프로젝트 파일을 읽을 수 없습니다.");
        var classes = dto.Classes.Count > 0 ? dto.Classes : LabelClass.DefaultTrypanBlue();
        LabelClass.UpgradePalette(classes);
        var colorById = classes.ToDictionary(c => c.Id, c => c.ColorHex);
        var p = new LabelProject { Name = dto.Name, FormatVersion = dto.FormatVersion, Classes = classes, Capture = dto.Capture, Preprocess = dto.Preprocess, AutoLabel = dto.AutoLabel };
        if (!string.IsNullOrWhiteSpace(p.AutoLabel.DetectorPath)) p.AutoLabel.DetectorPath = Path.GetFullPath(Path.Combine(dir, p.AutoLabel.DetectorPath));
        foreach (var i in dto.Images)
        {
            var item = new ImageItem
            {
                Path = Path.GetFullPath(Path.Combine(dir, i.Path)), Width = i.Width, Height = i.Height,
                SampleId = i.SampleId, Split = i.Split, IsDone = i.IsDone,
                Roi = i.Roi is { Length: 4 } a ? new PixelRect(a[0], a[1], a[2], a[3]) : null,
            };
            foreach (var b in i.Boxes)
                item.Boxes.Add(new BoxAnnotation
                {
                    X = b.X, Y = b.Y, Width = b.W, Height = b.H, ClassId = b.C < 0 ? BoxAnnotation.Unlabeled : b.C, SuggestedClassId = b.Sug,
                    IsPredicted = b.Pred || b.C < 0,   // 미확정 박스는 항상 점선(학습 제외)
                    Confidence = b.Conf,
                    ColorHex = b.C < 0 ? BoxAnnotation.UnlabeledColor : colorById.GetValueOrDefault(b.C, "#FFFFFF"),
                });
            p.Images.Add(item);
        }
        return p;
    }
}
