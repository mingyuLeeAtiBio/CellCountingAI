using System.IO;
using System.Text;
using CellCounting.Models;
using CellCounting.Services;
using CellCounting.ViewModels;
using Xunit;

namespace CellCounting.Tests;

/// <summary>라벨링 탭의 자동 라벨: 추론 탭과 독립된 모델, 프로젝트 저장, 신뢰도 임계값.</summary>
public class AutoLabelTests
{
    private static (MainViewModel Main, string Dir) Make()
    {
        var dir = TestImages.TempDir();
        var p = new LabelProject();
        p.Preprocess.Enabled = false;
        p.Images.Add(new ImageItem { Path = TestImages.WriteSolidPng(Path.Combine(dir, "a.png"), 400, 300, (120, 120, 160)), Width = 400, Height = 300 });
        var file = Path.Combine(dir, "project.json");
        ProjectStore.Save(p, file);
        var main = new MainViewModel();
        main.OpenProjectFrom(file);
        return (main, dir);
    }

    [Fact]
    public async Task AutoLabel_UsesOwnModel_WithoutInferenceTab()
    {
        var (main, dir) = Make(); var vm = main.Labeling;
        for (var i = 0; i < 200 && vm.IsBusy; i++) await Task.Delay(20);
        // 입력 400×400, 프레임 400×300 → 배율 1, 위아래 여백 50
        vm.Auto.DetectorPath = TinyOnnx.Write(Path.Combine(dir, "m.onnx"), 400, [100, 100, 130, 130, 0.9f, 0], [200, 200, 230, 230, 0.4f, 1]);
        vm.Auto.ConfThreshold = 0.5f;
        Assert.Null(main.Inference.Detector);

        await vm.AutoLabelCommand.ExecuteAsync(null);

        var b = Assert.Single(vm.CurrentImage!.Boxes);
        Assert.Equal((100, 50, 30, 30), ((int)Math.Round(b.X), (int)Math.Round(b.Y), (int)Math.Round(b.Width), (int)Math.Round(b.Height)));
        Assert.Equal(0, b.ClassId); Assert.True(b.IsPredicted);
        Assert.Null(main.Inference.Detector); Assert.Equal("", main.Inference.DetectorPath);   // 추론 탭은 그대로

        vm.RemovePredictedCommand.Execute(null);
        vm.Auto.ConfThreshold = 0.25f;                       // 같은 모델, 낮춘 임계값
        await vm.AutoLabelCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.CurrentImage.Boxes.Count);
    }

    [Fact]
    public async Task AutoLabel_Again_ReplacesSuggestions_AndSkipsJudged()
    {
        var (main, dir) = Make(); var vm = main.Labeling;
        for (var i = 0; i < 200 && vm.IsBusy; i++) await Task.Delay(20);
        vm.Auto.DetectorPath = TinyOnnx.Write(Path.Combine(dir, "m.onnx"), 400, [100, 100, 130, 130, 0.9f, 0], [200, 200, 230, 230, 0.8f, 1]);
        // 후보 박스(C)가 남긴 미확정 박스: 자동 라벨이 새 제안으로 바꾼다
        vm.CurrentImage!.Boxes.Add(new BoxAnnotation { X = 101, Y = 51, Width = 28, Height = 28, ClassId = BoxAnnotation.Unlabeled, IsPredicted = true });

        await vm.AutoLabelCommand.ExecuteAsync(null); await vm.AutoLabelCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.CurrentImage.Boxes.Count);                       // 두 번 눌러도 쌓이지 않는다

        var judged = vm.SelectedBox!; vm.LabelSelectedCommand.Execute(2);    // 모델 제안(0)과 다르게 판정
        await vm.AutoLabelCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.CurrentImage.Boxes.Count);
        Assert.Contains(judged, vm.CurrentImage.Boxes); Assert.Equal(2, judged.ClassId); Assert.False(judged.IsPredicted);
        Assert.True(vm.SelectedBox!.IsPredicted);                            // 판정하지 않은 박스가 선택된다
        Assert.Contains("1개는 건너뛰었습니다", main.Status);

        vm.Auto.ConfThreshold = 0.95f;                                       // 검출이 없으면 있던 제안을 지우지 않는다
        await vm.AutoLabelCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.CurrentImage.Boxes.Count);
    }

    [Fact]
    public void AutoLabelSettings_RoundTrip_AsRelativePath_AndFollowProject()
    {
        var (main, dir) = Make(); var vm = main.Labeling;
        Assert.False(main.IsDirty); Assert.Equal("모델 없음", vm.AutoModelName);
        var model = Path.Combine(dir, "runs", "best.onnx");
        vm.Auto.DetectorPath = model; vm.Auto.ConfThreshold = 0.4f;
        Assert.True(main.IsDirty); Assert.Equal("best.onnx", vm.AutoModelName);

        main.SaveProjectCommand.Execute(null);
        Assert.Contains("\"DetectorPath\": \"runs\\\\best.onnx\"", File.ReadAllText(main.ProjectPath!));
        var again = new MainViewModel(); again.OpenProjectFrom(main.ProjectPath!);
        Assert.Equal(model, again.Labeling.Auto.DetectorPath); Assert.Equal(0.4f, again.Labeling.Auto.ConfThreshold);
        Assert.False(again.IsDirty);

        again.NewProjectCommand.Execute(null);               // 다른 프로젝트로 바뀌면 설정도 바뀐다
        Assert.Equal("모델 없음", again.Labeling.AutoModelName);
    }

    [Fact]
    public void OldProjectWithoutAutoLabel_LoadsDefaults()
    {
        var file = Path.Combine(TestImages.TempDir(), "old.json");
        File.WriteAllText(file, "{\"Name\":\"old\",\"FormatVersion\":2,\"Images\":[]}");
        var p = ProjectStore.Load(file);
        Assert.Equal("", p.AutoLabel.DetectorPath); Assert.Equal(0.25f, p.AutoLabel.ConfThreshold);
    }
}

/// <summary>입력과 관계없이 정해진 검출([1, N, 6] = x1, y1, x2, y2, conf, cls)을 내는 최소 ONNX 모델을 protobuf 로 직접 쓴다.</summary>
internal static class TinyOnnx
{
    public static string Write(string path, int inputSize, params float[][] rows)
    {
        long[] outDims = [1, rows.Length, 6];
        var raw = rows.SelectMany(r => r).SelectMany(BitConverter.GetBytes).ToArray();
        var tensor = Join([.. outDims.Select(d => Int(1, d)), Int(2, 1), Str(8, "dets"), Bytes(9, raw)]);
        var node = Join(Str(1, "dets"), Str(2, "output"), Str(4, "Identity"));
        var graph = Join(Bytes(1, node), Str(2, "g"), Bytes(5, tensor), Bytes(11, Value("images", 1, 3, inputSize, inputSize)), Bytes(12, Value("output", outDims)));
        File.WriteAllBytes(path, Join(Int(1, 8), Bytes(7, graph), Bytes(8, Int(2, 13))));
        return path;
    }

    private static byte[] Value(string name, params long[] dims)
        => Join(Str(1, name), Bytes(2, Bytes(1, Join(Int(1, 1), Bytes(2, Join(dims.Select(d => Bytes(1, Int(1, d))).ToArray()))))));
    private static byte[] Join(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
    private static byte[] Int(int field, long v) => Join(Varint(field << 3), Varint(v));
    private static byte[] Str(int field, string s) => Bytes(field, Encoding.UTF8.GetBytes(s));
    private static byte[] Bytes(int field, byte[] b) => Join(Varint(field << 3 | 2), Varint(b.Length), b);
    private static byte[] Varint(long v)
    {
        var r = new List<byte>();
        do { var b = (byte)(v & 0x7F); v >>= 7; r.Add(v != 0 ? (byte)(b | 0x80) : b); } while (v != 0);
        return [.. r];
    }
}
