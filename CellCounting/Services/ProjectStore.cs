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
        public int C { get; set; }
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
        public List<BoxDto> Boxes { get; set; } = [];
    }
    private sealed class ProjectDto
    {
        public string Name { get; set; } = "";
        public int FormatVersion { get; set; } = 1;
        public List<LabelClass> Classes { get; set; } = [];
        public CaptureSettings Capture { get; set; } = new();
        public List<ImageDto> Images { get; set; } = [];
    }

    public static void Save(LabelProject p, string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var dto = new ProjectDto
        {
            Name = p.Name, FormatVersion = p.FormatVersion, Classes = p.Classes, Capture = p.Capture,
            Images = p.Images.Select(i => new ImageDto
            {
                Path = Path.GetRelativePath(dir, i.Path), Width = i.Width, Height = i.Height,
                SampleId = i.SampleId, Split = i.Split, IsDone = i.IsDone,
                Boxes = i.Boxes.Select(b => new BoxDto { X = b.X, Y = b.Y, W = b.Width, H = b.Height, C = b.ClassId, Pred = b.IsPredicted, Conf = b.Confidence }).ToList(),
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
        var colorById = classes.ToDictionary(c => c.Id, c => c.ColorHex);
        var p = new LabelProject { Name = dto.Name, FormatVersion = dto.FormatVersion, Classes = classes, Capture = dto.Capture };
        foreach (var i in dto.Images)
        {
            var item = new ImageItem
            {
                Path = Path.GetFullPath(Path.Combine(dir, i.Path)), Width = i.Width, Height = i.Height,
                SampleId = i.SampleId, Split = i.Split, IsDone = i.IsDone,
            };
            foreach (var b in i.Boxes)
                item.Boxes.Add(new BoxAnnotation
                {
                    X = b.X, Y = b.Y, Width = b.W, Height = b.H, ClassId = b.C, IsPredicted = b.Pred, Confidence = b.Conf,
                    ColorHex = colorById.GetValueOrDefault(b.C, "#FFFFFF"),
                });
            p.Images.Add(item);
        }
        return p;
    }
}
