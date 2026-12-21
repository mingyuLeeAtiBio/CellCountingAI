using System.IO;
using CellCounting.Models;
using CellCounting.Services;
using CellCounting.ViewModels;
using Xunit;

namespace CellCounting.Tests;

/// <summary>통합 갤러리의 키보드 라벨링 흐름: 미확정 박스, 판정 후 자동 이동, 되돌리기, 통계, 내보내기 보호.</summary>
public class KeyboardLabelingTests
{
    private static BoxAnnotation Unlabeled(double x, double y, int suggested = 0) => new()
    {
        X = x, Y = y, Width = 30, Height = 30, ClassId = BoxAnnotation.Unlabeled, SuggestedClassId = suggested,
        ColorHex = BoxAnnotation.UnlabeledColor, IsPredicted = true,
    };

    /// <summary>프레임 2장짜리 프로젝트. 첫 프레임에 미확정 박스 4개(읽는 순서가 섞이도록 추가), 둘째 프레임에 1개.</summary>
    private static (MainViewModel main, LabelingViewModel vm, ImageItem a, ImageItem b) Make()
    {
        var dir = TestImages.TempDir();
        var p = new LabelProject();
        var a = new ImageItem { Path = TestImages.WriteSolidPng(Path.Combine(dir, "a.png"), 400, 300, (120, 120, 160)), Width = 400, Height = 300 };
        a.Boxes.Add(Unlabeled(300, 20));            // 순서 2
        a.Boxes.Add(Unlabeled(20, 200, 1));         // 순서 3
        a.Boxes.Add(Unlabeled(20, 20));             // 순서 1
        a.Boxes.Add(Unlabeled(300, 200, 1));        // 순서 4
        var b = new ImageItem { Path = TestImages.WriteSolidPng(Path.Combine(dir, "b.png"), 400, 300, (120, 120, 160)), Width = 400, Height = 300 };
        b.Boxes.Add(Unlabeled(50, 50));
        p.Images.Add(a); p.Images.Add(b);
        var file = Path.Combine(dir, "project.json");
        ProjectStore.Save(p, file);
        var main = new MainViewModel();
        main.OpenProjectFrom(file);
        var vm = main.Labeling;
        return (main, vm, vm.Images[0], vm.Images[1]);
    }

    [Fact]
    public void Gallery_IsInReadingOrder_AndStaysPutWhenLabelled()
    {
        var (_, vm, _, _) = Make();
        Assert.Equal([(20.0, 20.0), (300, 20), (20, 200), (300, 200)], vm.GalleryItems.Select(b => (b.X, b.Y)).ToArray());
        var first = vm.GalleryItems[0];
        vm.SelectedBox = first;
        vm.LabelSelectedCommand.Execute(1);
        Assert.Same(first, vm.GalleryItems[0]);     // 라벨을 붙여도 자리가 바뀌지 않는다
    }

    [Fact]
    public void LabelSelected_AssignsClass_ThenAdvancesToNextUnlabeled()
    {
        var (main, vm, _, _) = Make();
        vm.SelectedBox = vm.GalleryItems[0];
        vm.LabelSelectedCommand.Execute(0);                 // '1' 키 → live

        var first = vm.GalleryItems[0];
        Assert.Equal(0, first.ClassId); Assert.False(first.IsPredicted); Assert.False(first.IsUnlabeled);
        Assert.Equal("#0B7A75", first.ColorHex);
        Assert.Same(vm.GalleryItems[1], vm.SelectedBox);    // 다음 미확정으로 이동
        Assert.True(main.IsDirty);

        vm.LabelSelectedCommand.Execute("1");               // 문자열 인수도 받는다 → dead
        Assert.Equal(1, vm.GalleryItems[1].ClassId);
        Assert.Same(vm.GalleryItems[2], vm.SelectedBox);

        // 이미 판정한 박스를 건너뛴다: 4번째를 먼저 판정하고 3번째에서 판정하면 남은 미확정이 없어 그 자리에 머문다
        vm.SelectedBox = vm.GalleryItems[3]; vm.LabelSelectedCommand.Execute(0);
        Assert.Same(vm.GalleryItems[2], vm.SelectedBox);    // 순환해서 남은 미확정(3번째)으로
        vm.LabelSelectedCommand.Execute(0);
        Assert.Same(vm.GalleryItems[2], vm.SelectedBox);
        Assert.DoesNotContain(vm.GalleryItems, b => b.IsUnlabeled);
    }

    [Fact]
    public void SelectedBoxClassName_FollowsSelectionLabelAndUndo()
    {
        var (_, vm, _, _) = Make();
        vm.SelectedBox = null; Assert.Equal("", vm.SelectedBoxClassName);
        vm.SelectedBox = vm.GalleryItems[0]; Assert.Equal("미확정", vm.SelectedBoxClassName);
        var raised = 0; vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.SelectedBoxClassName)) raised++; };
        vm.SelectClassCommand.Execute(1);               // 선택은 그대로, 클래스만 바뀐다
        Assert.Equal("dead", vm.SelectedBoxClassName); Assert.Equal(1, raised);
        vm.UndoCommand.Execute(null);
        Assert.Equal("미확정", vm.SelectedBoxClassName); Assert.Equal(2, raised);
        Assert.Equal([1, 2, 3, 4], vm.Classes.Select(c => c.KeyNumber));
    }

    [Fact]
    public void LabelSelected_WithNothingSelected_OnlySelects()
    {
        var (_, vm, _, _) = Make();
        vm.SelectedBox = null;
        vm.LabelSelectedCommand.Execute(1);
        Assert.Same(vm.GalleryItems[0], vm.SelectedBox);
        Assert.True(vm.GalleryItems[0].IsUnlabeled);        // 엉뚱한 박스에 라벨이 붙지 않는다
    }

    [Fact]
    public void Unlabel_And_Undo_RestoreState()
    {
        var (_, vm, _, _) = Make();
        var box = vm.GalleryItems[0];
        vm.SelectedBox = box; vm.LabelSelectedCommand.Execute(1);
        vm.SelectedBox = box; vm.UnlabelSelectedCommand.Execute(null);
        Assert.True(box.IsUnlabeled); Assert.True(box.IsPredicted); Assert.Equal(BoxAnnotation.UnlabeledColor, box.ColorHex);
        Assert.Same(box, vm.SelectedBox);                   // 되돌릴 때는 그 자리에 머문다

        vm.UndoCommand.Execute(null);                       // 미확정 취소 → dead
        Assert.Equal(1, box.ClassId); Assert.False(box.IsPredicted);
        vm.UndoCommand.Execute(null);                       // 판정 취소 → 미확정
        Assert.True(box.IsUnlabeled);
        Assert.False(vm.UndoCommand.CanExecute(null));
    }

    [Fact]
    public void NextBox_WalksGallery_ThenMovesToNextFrame_AndBack()
    {
        var (_, vm, a, b) = Make();
        vm.SelectedBox = null;
        for (var i = 0; i < 4; i++) { vm.NextBoxCommand.Execute(null); Assert.Same(vm.GalleryItems[i], vm.SelectedBox); }
        vm.NextBoxCommand.Execute(null);                    // 마지막 박스에서 Tab → 다음 프레임의 첫 박스
        Assert.Same(b, vm.CurrentImage);
        Assert.Same(b.Boxes[0], vm.SelectedBox);
        vm.PrevBoxCommand.Execute(null);                    // 첫 박스에서 Shift+Tab → 이전 프레임의 마지막 박스
        Assert.Same(a, vm.CurrentImage);
        Assert.Same(vm.GalleryItems[^1], vm.SelectedBox);
    }

    [Fact]
    public void Delete_SelectsNeighbour_AndUndoRestoresBox()
    {
        var (_, vm, a, _) = Make();
        var second = vm.GalleryItems[1]; var third = vm.GalleryItems[2];
        vm.SelectedBox = second;
        vm.DeleteSelectedBoxCommand.Execute(null);
        Assert.DoesNotContain(second, a.Boxes);
        Assert.Same(third, vm.SelectedBox);
        vm.UndoCommand.Execute(null);
        Assert.Contains(second, a.Boxes);
        Assert.Equal(4, vm.GalleryItems.Count);
    }

    [Fact]
    public void Stats_CountOnlyConfirmedLabels_AndFlagDisagreements()
    {
        var (_, vm, _, _) = Make();
        Assert.Contains("미확정 4", vm.FrameStats);
        Assert.Contains("진행 0/4", vm.FrameStats);
        vm.SelectedBox = vm.GalleryItems[0]; vm.LabelSelectedCommand.Execute(0);    // live (추정 live)
        vm.LabelSelectedCommand.Execute(0);                                         // live (추정 live)
        vm.LabelSelectedCommand.Execute(0);                                         // live 인데 추정은 dead → 불일치
        vm.LabelSelectedCommand.Execute(1);                                         // dead (추정 dead)

        Assert.Contains("live 3", vm.FrameStats); Assert.Contains("dead 1", vm.FrameStats);
        Assert.Contains("미확정 0", vm.FrameStats); Assert.Contains("생존율 75.0%", vm.FrameStats);
        Assert.Contains("진행 4/4", vm.FrameStats); Assert.Contains("추정과 다름 1", vm.FrameStats);
        Assert.Contains("전체 2장", vm.ProjectStats); Assert.Contains("미확정 1", vm.ProjectStats);
        Assert.Contains($"dead 1/{LabelingViewModel.TargetDead}", vm.ProjectStats);

        vm.ShowDisagreementsOnly = true;
        Assert.Single(vm.GalleryItems);
        Assert.Equal(1, vm.GalleryItems[0].SuggestedClassId);
    }

    [Fact]
    public void UnlabeledBoxes_RoundTripThroughProjectFile_AndAreNeverExported()
    {
        var dir = TestImages.TempDir();
        var p = new LabelProject();
        var img = new ImageItem { Path = TestImages.WriteSolidPng(Path.Combine(dir, "a.png"), 200, 100, (120, 120, 160)), Width = 200, Height = 100, Split = "train" };
        img.Boxes.Add(Unlabeled(10, 10, suggested: 1));
        img.Boxes.Add(new BoxAnnotation { X = 100, Y = 40, Width = 20, Height = 20, ClassId = 0 });
        p.Images.Add(img);
        var file = Path.Combine(dir, "project.json");
        ProjectStore.Save(p, file);
        var q = ProjectStore.Load(file);

        var u = q.Images[0].Boxes[0];
        Assert.True(u.IsUnlabeled); Assert.True(u.IsPredicted); Assert.Equal(1, u.SuggestedClassId);
        Assert.Equal(BoxAnnotation.UnlabeledColor, u.ColorHex);

        // predictedAsLabels 를 켜도 미확정(클래스 없음)은 내보내지 않는다
        var s = YoloExporter.Export(q, Path.Combine(dir, "yolo"), 0.2, predictedAsLabels: true);
        Assert.Equal(1, s.TrainBoxes);
        var line = File.ReadAllLines(Path.Combine(dir, "yolo", "labels", "train", "a.txt")).Single();
        Assert.StartsWith("0 ", line);
    }

    [Fact]
    public void AcceptPredicted_ConfirmsModelSuggestions_ButLeavesUnlabeledAlone()
    {
        var (_, vm, a, _) = Make();
        var model = new BoxAnnotation { X = 150, Y = 100, Width = 30, Height = 30, ClassId = 1, SuggestedClassId = 1, ColorHex = "#E74C3C", IsPredicted = true };
        a.Boxes.Add(model);
        vm.AcceptPredictedCommand.Execute(null);
        Assert.False(model.IsPredicted);
        Assert.Equal(4, a.Boxes.Count(b => b.IsUnlabeled && b.IsPredicted));
    }
}
