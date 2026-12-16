using CellCounting.Models;
using CellCounting.Services;
using CellCounting.ViewModels;
using Xunit;

namespace CellCounting.Tests;

/// <summary>후보 박스(C)를 다시 눌러도 이미 판정한 세포 위에 후보가 겹치지 않아야 한다.</summary>
public class SkipJudgedTests
{
    private static BoxAnnotation B(double x, double y, double w, double h) => new() { X = x, Y = y, Width = w, Height = h, ClassId = 0 };

    [Fact]
    public void Overlap_Rules()
    {
        var cell = new Detection(100, 100, 124, 124, 0, 1f);
        Assert.True(LabelingViewModel.IsAlreadyJudged(cell, [B(96, 96, 32, 32)]));                       // 헐겁게 그린 박스
        Assert.True(LabelingViewModel.IsAlreadyJudged(cell, [B(80, 80, 90, 90)]));                       // cluster 로 판정한 덩어리 안의 세포
        Assert.True(LabelingViewModel.IsAlreadyJudged(new Detection(100, 100, 152, 124, 2, 1f), [B(100, 100, 24, 24), B(128, 100, 24, 24)]));   // 판정한 두 세포를 묶은 후보
        Assert.False(LabelingViewModel.IsAlreadyJudged(cell, [B(120, 100, 24, 24)]));                    // 살짝 겹친 이웃 세포
        Assert.False(LabelingViewModel.IsAlreadyJudged(cell, []));
    }

    [Fact]
    public async Task ProposingAgain_KeepsJudged_AndSelectsFirstUnjudged()
    {
        var dir = TestImages.TempDir(); const int w = 600, h = 400;
        var cells = new[] { (80, 80), (200, 90), (320, 80), (450, 90), (90, 250), (210, 260), (330, 250), (460, 260), (520, 340) };
        var data = new byte[w * h * 3]; var rng = new Random(3);
        for (var i = 0; i < w * h; i++)
        {
            var dark = cells.Any(c => Math.Pow(i % w - c.Item1, 2) + Math.Pow(i / w - c.Item2, 2) <= 144);
            data[i * 3] = data[i * 3 + 1] = data[i * 3 + 2] = (byte)((dark ? 80 : 160) + rng.Next(-2, 3));
        }
        var png = System.IO.Path.Combine(dir, "a.png"); ImageUtils.SavePng(new ImageUtils.RgbBuffer { Data = data, Width = w, Height = h }, png);
        var p = new LabelProject(); p.Preprocess.AutoRoi = false; p.Images.Add(new ImageItem { Path = png, Width = w, Height = h });
        var file = System.IO.Path.Combine(dir, "project.json"); ProjectStore.Save(p, file);
        var main = new MainViewModel(); main.OpenProjectFrom(file); var vm = main.Labeling;
        for (var i = 0; i < 500 && (vm.IsBusy || vm.CurrentBitmap is null); i++) await Task.Delay(10);

        await vm.ProposeCandidatesCommand.ExecuteAsync(null);
        Assert.Equal(cells.Length, vm.CurrentImage!.Boxes.Count);
        vm.LabelSelectedCommand.Execute(0); vm.LabelSelectedCommand.Execute(1); vm.LabelSelectedCommand.Execute(0);
        var judged = vm.CurrentImage.Boxes.Where(b => !b.IsPredicted).ToList(); Assert.Equal(3, judged.Count);

        await vm.ProposeCandidatesCommand.ExecuteAsync(null);
        Assert.Equal(cells.Length, vm.CurrentImage.Boxes.Count);                       // 겹친 박스가 생기지 않는다
        Assert.All(judged, b => Assert.Contains(b, vm.CurrentImage.Boxes));
        Assert.True(vm.SelectedBox!.IsUnlabeled);
        Assert.Contains("3개 건너뜀", main.Status);
    }
}
