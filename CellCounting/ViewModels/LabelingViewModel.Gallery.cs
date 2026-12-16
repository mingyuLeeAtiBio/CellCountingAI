using System.Collections.ObjectModel;
using CellCounting.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CellCounting.ViewModels;

/// <summary>
/// 라벨링 탭의 박스 갤러리: 통합 목록, 키보드 라벨링(다음/이전, 숫자키로 판정 후 자동 이동), 통계, 되돌리기.
///
/// 원칙: 후보 박스는 "미확정"(클래스 없음)으로 만들고 사람이 판정한다. 규칙의 추정은 SuggestedClassId 에 숨겨 두었다가
/// 라벨링 뒤 "사람과 추정이 다른 세포만 보기" 검수에 쓴다. 미리 색이 칠해져 있으면 애매한 세포에서 사람이 제안을 따라가
/// 학습 데이터에 규칙의 오류가 섞이기 때문이다.
/// </summary>
public sealed partial class LabelingViewModel
{
    /// <summary>클래스별 보기와 드롭 대상에서 "미확정"을 나타내는 가짜 클래스.</summary>
    public static readonly LabelClass UnlabeledClass = new() { Id = BoxAnnotation.Unlabeled, Name = "미확정", ColorHex = BoxAnnotation.UnlabeledColor };

    /// <summary>1차 모델을 학습할 만한 라벨 수(세포 = live+dead). 통계 줄의 목표 대비 진행 표시에 쓴다.</summary>
    public const int TargetCells = 4000, TargetDead = 800;

    /// <summary>통합 갤러리에 보이는 박스(읽는 순서: 위→아래, 왼쪽→오른쪽). 라벨을 붙여도 순서가 바뀌지 않는다.</summary>
    public ObservableCollection<BoxAnnotation> GalleryItems { get; } = [];

    /// <summary>true 면 클래스별 칸 보기(드래그로 이동, 검수용), false 면 통합 갤러리(키보드 라벨링용).</summary>
    [ObservableProperty] private bool _showByClass;
    /// <summary>사람의 라벨과 규칙/모델의 추정이 다른 박스만 보여 준다(잘못 누른 키를 잡는 검수).</summary>
    [ObservableProperty] private bool _showDisagreementsOnly;
    /// <summary>자동 라벨(모델 제안)도 클래스를 숨기고 미확정으로 만든다. 모델이 아직 부정확할 때 편향을 피하려고 쓴다.</summary>
    [ObservableProperty] private bool _hideModelSuggestions;

    [ObservableProperty] private string _frameStats = "";
    [ObservableProperty] private string _projectStats = "";

    partial void OnShowDisagreementsOnlyChanged(bool value) => RebuildGallery();

    // ---------- 목록 ----------

    private static bool IsLabeled(BoxAnnotation b) => !b.IsUnlabeled && !b.IsPredicted;
    private static bool Disagrees(BoxAnnotation b) => IsLabeled(b) && b.SuggestedClassId >= 0 && b.SuggestedClassId != b.ClassId;

    private bool _rebuildingGallery;

    /// <summary>현재 이미지의 박스로 통합 갤러리 목록을 다시 만든다. 선택은 유지한다.</summary>
    private void RebuildGallery()
    {
        var keep = SelectedBox;
        _rebuildingGallery = true;
        try
        {
            GalleryItems.Clear();
            if (CurrentImage != null)
            {
                IEnumerable<BoxAnnotation> boxes = CurrentImage.Boxes;
                if (ShowDisagreementsOnly) boxes = boxes.Where(Disagrees);
                var list = boxes.ToList();
                // 읽는 순서: 박스 높이 중앙값의 1.5배를 한 줄로 보고 줄 → x 순으로 정렬
                var hs = list.Select(b => b.Height).OrderBy(v => v).ToList();
                var band = Math.Max(16.0, (hs.Count > 0 ? hs[hs.Count / 2] : 32.0) * 1.5);
                foreach (var b in list.OrderBy(b => (int)(b.CenterY / band)).ThenBy(b => b.CenterX)) GalleryItems.Add(b);
            }
        }
        finally { _rebuildingGallery = false; }
        SelectedBox = keep != null && CurrentImage != null && CurrentImage.Boxes.Contains(keep) ? keep : null;
    }

    // ---------- 되돌리기 ----------

    private readonly Stack<(string What, Action Undo)> _undo = new();

    private void PushUndo(string what, Action undo) { _undo.Push((what, undo)); UndoCommand.NotifyCanExecuteChanged(); }

    private bool CanUndo() => _undo.Count > 0;

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        if (_undo.Count == 0) return;
        var (what, undo) = _undo.Pop(); UndoCommand.NotifyCanExecuteChanged();
        undo();
        AfterLabelsChanged();
        _main.Status = $"되돌림: {what}";
    }

    // ---------- 클래스 지정 ----------

    private static void Apply(BoxAnnotation b, LabelClass cls)
    {
        if (cls.Id < 0) { b.ClassId = BoxAnnotation.Unlabeled; b.ColorHex = BoxAnnotation.UnlabeledColor; b.IsPredicted = true; }
        else { b.ClassId = cls.Id; b.ColorHex = cls.ColorHex; b.IsPredicted = false; }
    }

    /// <summary>
    /// 박스들에 클래스를 지정한다(사람의 판정이므로 확정 상태가 된다). 대상이 <see cref="UnlabeledClass"/> 면 미확정으로 되돌린다.
    /// 갤러리 드롭, 숫자키, 클래스 버튼이 모두 이 명령을 쓴다. Ctrl+Z 로 되돌릴 수 있다.
    /// </summary>
    [RelayCommand]
    private void ChangeClass(BoxDropArgs? args)
    {
        if (args is null || args.Target is not LabelClass cls || args.Boxes.Count == 0) return;
        var before = new List<(BoxAnnotation Box, int ClassId, string ColorHex, bool IsPredicted)>();
        foreach (var b in args.Boxes)
        {
            var same = cls.Id < 0 ? b.IsUnlabeled : b.ClassId == cls.Id && !b.IsPredicted;
            if (same) continue;
            before.Add((b, b.ClassId, b.ColorHex, b.IsPredicted));
            Apply(b, cls);
        }
        if (before.Count == 0) return;
        PushUndo($"{before.Count}개 박스 → {cls.Name}", () =>
        {
            foreach (var (box, id, color, pred) in before) { box.ClassId = id; box.ColorHex = color; box.IsPredicted = pred; }
        });
        AfterLabelsChanged();
        _main.Status = $"{before.Count}개 박스 → {cls.Name}";
    }

    /// <summary>선택한 박스의 클래스 이름(오른쪽 패널 표시용). 선택이 없으면 빈 문자열.</summary>
    public string SelectedBoxClassName => SelectedBox is not { } b ? ""
        : b.IsUnlabeled ? UnlabeledClass.Name
        : Classes.FirstOrDefault(c => c.Id == b.ClassId)?.Name ?? $"class {b.ClassId}";

    partial void OnSelectedBoxChanged(BoxAnnotation? value) => OnPropertyChanged(nameof(SelectedBoxClassName));

    private void AfterLabelsChanged()
    {
        OnPropertyChanged(nameof(SelectedBoxClassName));
        _main.MarkDirty();
        UpdateSummary();
        if (ShowDisagreementsOnly) RebuildGallery();
    }

    /// <summary>
    /// 숫자키 라벨링: 선택한 박스에 클래스를 지정하고 다음 미확정 박스로 넘어간다. 인수는 클래스 Id(int 또는 문자열).
    /// 선택이 없으면 첫 미확정 박스를 선택만 한다(실수로 엉뚱한 박스에 라벨이 붙지 않게).
    /// </summary>
    [RelayCommand]
    private void LabelSelected(object? param)
    {
        var id = param switch { int i => i, string s when int.TryParse(s, out var v) => v, _ => int.MinValue };
        var cls = id < 0 ? (id == BoxAnnotation.Unlabeled ? UnlabeledClass : null) : Classes.FirstOrDefault(c => c.Id == id);
        if (cls is null) return;
        if (SelectedBox is null) { SelectedBox = GalleryItems.FirstOrDefault(b => !IsLabeled(b)) ?? GalleryItems.FirstOrDefault(); return; }
        var current = SelectedBox;
        if (cls.Id >= 0) SelectedClass = cls;
        ChangeClass(new BoxDropArgs([current], cls));
        if (cls.Id < 0) return;   // 미확정으로 되돌릴 때는 그 자리에 머문다

        var next = NextUnlabeledAfter(current);
        if (next != null) SelectedBox = next;
        else _main.Status = $"이 프레임의 미확정 박스를 모두 판정했습니다. Tab 으로 다음 프레임으로 넘어갑니다. ({FrameStats})";
    }

    /// <summary>미확정으로 되돌리기(0 / Backspace).</summary>
    [RelayCommand]
    private void UnlabelSelected() => LabelSelected(BoxAnnotation.Unlabeled);

    private BoxAnnotation? NextUnlabeledAfter(BoxAnnotation current)
    {
        var n = GalleryItems.Count; if (n == 0) return null;
        var start = GalleryItems.IndexOf(current);
        for (var k = 1; k <= n; k++)
        {
            var b = GalleryItems[((start < 0 ? -1 : start) + k) % n];
            if (!IsLabeled(b) && !ReferenceEquals(b, current)) return b;
        }
        return null;
    }

    // ---------- 전체 보기 / 확대 ----------

    /// <summary>true = 프레임 전체 보기, false(기본) = 선택한 박스를 확대해 따라간다.</summary>
    [ObservableProperty] private bool _isOverview;

    /// <summary>전체 보기와 확대를 오간다(F). 선택이 없으면 이미 전체가 보이는 상태이므로 첫 미확정 박스를 골라 확대한다.</summary>
    [RelayCommand]
    private void ToggleOverview()
    {
        if (SelectedBox is null)
        {
            var first = GalleryItems.FirstOrDefault(b => !IsLabeled(b)) ?? GalleryItems.FirstOrDefault();
            if (first is null) return;
            IsOverview = false; SelectedBox = first;
        }
        else IsOverview = !IsOverview;
    }

    // ---------- 이동 ----------

    /// <summary>다음 박스(Tab). 마지막 박스에서는 다음 프레임의 첫 박스로 넘어간다.</summary>
    [RelayCommand]
    private void NextBox()
    {
        if (GalleryItems.Count == 0) { if (CanNext()) { NextImage(); SelectedBox = GalleryItems.FirstOrDefault(); } return; }
        var i = SelectedBox is null ? -1 : GalleryItems.IndexOf(SelectedBox);
        if (i + 1 < GalleryItems.Count) { SelectedBox = GalleryItems[i + 1]; return; }
        if (CanNext()) { NextImage(); SelectedBox = GalleryItems.FirstOrDefault(); }
        else _main.Status = "마지막 프레임의 마지막 박스입니다.";
    }

    /// <summary>이전 박스(Shift+Tab). 첫 박스에서는 이전 프레임의 마지막 박스로 넘어간다.</summary>
    [RelayCommand]
    private void PrevBox()
    {
        if (GalleryItems.Count == 0) { if (CanPrev()) { PrevImage(); SelectedBox = GalleryItems.LastOrDefault(); } return; }
        var i = SelectedBox is null ? GalleryItems.Count : GalleryItems.IndexOf(SelectedBox);
        if (i - 1 >= 0) { SelectedBox = GalleryItems[i - 1]; return; }
        if (CanPrev()) { PrevImage(); SelectedBox = GalleryItems.LastOrDefault(); }
    }

    // ---------- 삭제 ----------

    /// <summary>선택한 박스를 지운다(세포가 아닌 것). 지운 자리의 다음 박스를 선택한다. Ctrl+Z 로 되돌릴 수 있다.</summary>
    [RelayCommand]
    private void DeleteSelectedBox()
    {
        var img = CurrentImage; var box = SelectedBox;
        if (img is null || box is null) return;
        var index = img.Boxes.IndexOf(box); if (index < 0) return;
        var gi = GalleryItems.IndexOf(box);
        img.Boxes.RemoveAt(index);
        PushUndo("박스 삭제", () => { if (Images.Contains(img)) { img.Boxes.Insert(Math.Min(index, img.Boxes.Count), box); if (CurrentImage == img) SelectedBox = box; } });
        SelectedBox = GalleryItems.Count == 0 ? null : GalleryItems[Math.Clamp(gi, 0, GalleryItems.Count - 1)];
    }

    // ---------- 통계 ----------

    private sealed class Tally
    {
        public readonly Dictionary<int, int> PerClass = [];
        public int Unconfirmed, Total, Live, Dead, Disagree;
        public void Add(BoxAnnotation b, IReadOnlyDictionary<int, ViabilityRole> roles)
        {
            Total++;
            if (!IsLabeled(b)) { Unconfirmed++; return; }
            PerClass[b.ClassId] = PerClass.GetValueOrDefault(b.ClassId) + 1;
            switch (roles.GetValueOrDefault(b.ClassId, ViabilityRole.None)) { case ViabilityRole.Live: Live++; break; case ViabilityRole.Dead: Dead++; break; }
            if (Disagrees(b)) Disagree++;
        }
        public string Viability => Live + Dead == 0 ? "-" : $"{100.0 * Live / (Live + Dead):F1}%";
    }

    private string Describe(Tally t)
        => string.Join(" · ", Classes.Select(c => $"{c.Name} {t.PerClass.GetValueOrDefault(c.Id)}")) + $" · 미확정 {t.Unconfirmed}";

    /// <summary>현재 프레임과 프로젝트 전체의 라벨 통계를 갱신한다. 확정된 라벨만 클래스에 세고, 점선(미확정·모델 제안)은 미확정으로 센다.</summary>
    private void UpdateStats()
    {
        var roles = Classes.ToDictionary(c => c.Id, c => c.Role);
        if (CurrentImage is null) FrameStats = "";
        else
        {
            var f = new Tally();
            foreach (var b in CurrentImage.Boxes) f.Add(b, roles);
            FrameStats = $"{Describe(f)}  |  생존율 {f.Viability}  |  진행 {f.Total - f.Unconfirmed}/{f.Total}"
                         + (f.Disagree > 0 ? $"  |  추정과 다름 {f.Disagree}" : "");
        }
        var p = new Tally();
        foreach (var img in Images) foreach (var b in img.Boxes) p.Add(b, roles);
        ProjectStats = Images.Count == 0 ? ""
            : $"전체 {Images.Count}장: {Describe(p)}  |  생존율 {p.Viability}  |  1차 모델 목표: 세포 {p.Live + p.Dead}/{TargetCells}, dead {p.Dead}/{TargetDead}";
    }
}
