using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using CellCounting.Models;
using CellCounting.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace CellCounting.ViewModels;

public sealed partial class LabelingViewModel : ObservableObject
{
    private static readonly string[] ImageExts = [".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff"];
    private readonly MainViewModel _main;

    public ObservableCollection<ImageItem> Images { get; } = [];
    public ObservableCollection<LabelClass> Classes { get; } = [];

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(NextImageCommand), nameof(PrevImageCommand), nameof(AutoLabelCommand))]
    private ImageItem? _currentImage;
    [ObservableProperty] private BitmapSource? _currentBitmap;
    [ObservableProperty] private BoxAnnotation? _selectedBox;
    [ObservableProperty] private LabelClass? _selectedClass;
    [ObservableProperty] private double _zoom = 1.0;
    [ObservableProperty] private string _classSummary = "";
    [ObservableProperty] private bool _isBusy;

    public int LabeledCount => Images.Count(i => i.Boxes.Count > 0 || i.IsDone);
    public int TotalBoxes => Images.Sum(i => i.Boxes.Count);

    public LabelingViewModel(MainViewModel main)
    {
        _main = main;
        Images.CollectionChanged += (_, _) => NotifyCounts();
    }

    public void LoadFromProject(LabelProject p)
    {
        Images.Clear();
        foreach (var i in p.Images) { HookBoxes(i); Images.Add(i); }
        Classes.Clear();
        foreach (var c in p.Classes.OrderBy(c => c.Id)) Classes.Add(c);
        SelectedClass = Classes.FirstOrDefault();
        CurrentImage = Images.FirstOrDefault();
    }

    public void FlushToProject(LabelProject p)
    {
        p.Images = Images.ToList();
        p.Classes = Classes.ToList();
    }

    private void HookBoxes(ImageItem i)
    {
        i.Boxes.CollectionChanged -= OnBoxesChanged;
        i.Boxes.CollectionChanged += OnBoxesChanged;
    }

    private void OnBoxesChanged(object? s, NotifyCollectionChangedEventArgs e)
    {
        _main.MarkDirty();
        UpdateSummary();
        NotifyCounts();
    }

    private void NotifyCounts()
    {
        OnPropertyChanged(nameof(LabeledCount));
        OnPropertyChanged(nameof(TotalBoxes));
    }

    partial void OnCurrentImageChanged(ImageItem? value)
    {
        SelectedBox = null;
        if (value is null) { CurrentBitmap = null; ClassSummary = ""; return; }
        try
        {
            var bmp = ImageUtils.LoadBitmap(value.Path);
            if (value.Width == 0) { value.Width = bmp.PixelWidth; value.Height = bmp.PixelHeight; }
            CurrentBitmap = bmp;
        }
        catch (Exception ex)
        {
            CurrentBitmap = null;
            _main.Status = $"이미지 로드 실패: {ex.Message}";
        }
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        if (CurrentImage is null) { ClassSummary = ""; return; }
        var parts = Classes.Select(c => $"{c.Name}: {CurrentImage.Boxes.Count(b => b.ClassId == c.Id)}");
        var pred = CurrentImage.Boxes.Count(b => b.IsPredicted);
        ClassSummary = string.Join("   ", parts) + (pred > 0 ? $"   (미확정 예측 {pred})" : "");
    }

    // ---------- 이미지 추가 ----------

    [RelayCommand]
    private void AddImages()
    {
        var dlg = new OpenFileDialog
        {
            Multiselect = true, Title = "이미지 추가",
            Filter = "이미지|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff|모든 파일|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        AddPaths(dlg.FileNames, sampleId: "");
    }

    [RelayCommand]
    private void AddFolder()
    {
        var dlg = new OpenFolderDialog { Title = "이미지 폴더 추가 (하위 폴더명이 샘플 ID 가 됩니다)" };
        if (dlg.ShowDialog() != true) return;
        var root = dlg.FolderName;
        var files = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(f => ImageExts.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        var added = 0;
        foreach (var g in files.GroupBy(f => Path.GetRelativePath(root, Path.GetDirectoryName(f)!)))
        {
            var sample = g.Key == "." ? Path.GetFileName(root) : g.Key.Replace('\\', '/');
            added += AddPaths(g, sample);
        }
        _main.Status = $"{added}장 추가됨 ({root})";
    }

    private int AddPaths(IEnumerable<string> paths, string sampleId)
    {
        var existing = Images.Select(i => i.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = 0;
        foreach (var p in paths)
        {
            var full = Path.GetFullPath(p);
            if (!existing.Add(full)) continue;
            var item = new ImageItem { Path = full, SampleId = sampleId };
            try { (item.Width, item.Height) = ImageUtils.ReadSize(full); } catch { /* 열 때 재시도 */ }
            HookBoxes(item);
            Images.Add(item);
            added++;
        }
        if (added > 0) { _main.MarkDirty(); CurrentImage ??= Images.FirstOrDefault(); }
        return added;
    }

    [RelayCommand]
    private void RemoveCurrentImage()
    {
        if (CurrentImage is null) return;
        var idx = Images.IndexOf(CurrentImage);
        Images.Remove(CurrentImage);
        CurrentImage = Images.Count == 0 ? null : Images[Math.Min(idx, Images.Count - 1)];
        _main.MarkDirty();
    }

    // ---------- 탐색 ----------

    private bool CanNext() => CurrentImage != null && Images.IndexOf(CurrentImage) < Images.Count - 1;
    private bool CanPrev() => CurrentImage != null && Images.IndexOf(CurrentImage) > 0;

    [RelayCommand(CanExecute = nameof(CanNext))]
    private void NextImage() => CurrentImage = Images[Images.IndexOf(CurrentImage!) + 1];

    [RelayCommand(CanExecute = nameof(CanPrev))]
    private void PrevImage() => CurrentImage = Images[Images.IndexOf(CurrentImage!) - 1];

    // ---------- 박스 편집 ----------

    [RelayCommand]
    private void SelectClass(object? param)
    {
        var id = param switch { int i => i, string s when int.TryParse(s, out var v) => v, _ => -1 };
        var cls = Classes.FirstOrDefault(c => c.Id == id);
        if (cls is null) return;
        SelectedClass = cls;
        // 선택된 박스가 있으면 그 박스의 클래스를 바꾼다
        if (SelectedBox != null)
        {
            SelectedBox.ClassId = cls.Id; SelectedBox.ColorHex = cls.ColorHex; SelectedBox.IsPredicted = false;
            _main.MarkDirty(); UpdateSummary();
        }
    }

    [RelayCommand]
    private void DeleteSelectedBox()
    {
        if (SelectedBox is null || CurrentImage is null) return;
        CurrentImage.Boxes.Remove(SelectedBox);
        SelectedBox = null;
    }

    [RelayCommand]
    private void ClearBoxes()
    {
        if (CurrentImage is null || CurrentImage.Boxes.Count == 0) return;
        if (MessageBox.Show("현재 이미지의 박스를 모두 지울까요?", "확인", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        CurrentImage.Boxes.Clear();
        SelectedBox = null;
    }

    [RelayCommand]
    private void AcceptPredicted()
    {
        if (CurrentImage is null) return;
        foreach (var b in CurrentImage.Boxes) b.IsPredicted = false;
        _main.MarkDirty(); UpdateSummary();
    }

    [RelayCommand]
    private void RemovePredicted()
    {
        if (CurrentImage is null) return;
        foreach (var b in CurrentImage.Boxes.Where(b => b.IsPredicted).ToList()) CurrentImage.Boxes.Remove(b);
    }

    [RelayCommand]
    private void ToggleDone()
    {
        if (CurrentImage is null) return;
        CurrentImage.IsDone = !CurrentImage.IsDone;
        _main.MarkDirty(); NotifyCounts();
        if (CurrentImage.IsDone && CanNext()) NextImage();
    }

    public void OnBoxCreated(BoxAnnotation box) { /* 캔버스가 Boxes 에 직접 추가 → CollectionChanged 로 처리됨 */ }

    // ---------- 모델 보조 라벨링 ----------

    private bool CanAutoLabel() => CurrentImage != null && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanAutoLabel))]
    private async Task AutoLabelAsync()
    {
        if (CurrentImage is null || CurrentBitmap is null) return;
        var det = _main.Inference.Detector;
        if (det is null)
        {
            MessageBox.Show("추론 탭에서 먼저 ONNX 모델을 불러오세요.", "모델 없음", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        IsBusy = true;
        try
        {
            var bmp = CurrentBitmap; var img = CurrentImage;
            var dets = await Task.Run(() => _main.Inference.RunPipeline(bmp));
            var colors = Classes.ToDictionary(c => c.Id, c => c.ColorHex);
            foreach (var d in dets)
            {
                img.Boxes.Add(new BoxAnnotation
                {
                    X = d.X1, Y = d.Y1, Width = d.Width, Height = d.Height,
                    ClassId = d.ClassId, ColorHex = colors.GetValueOrDefault(d.ClassId, "#FFFFFF"),
                    IsPredicted = true, Confidence = d.Score,
                });
            }
            _main.Status = $"자동 라벨: {dets.Count}개 제안 (점선). 확인 후 '예측 확정'을 누르세요.";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "자동 라벨 실패", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { IsBusy = false; }
    }

    // ---------- 내보내기 ----------

    [RelayCommand]
    private void ExportYolo()
    {
        var dlg = new OpenFolderDialog { Title = "YOLO 데이터셋 출력 폴더 선택" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            FlushToProject(_main.Project);
            var s = YoloExporter.Export(_main.Project, dlg.FolderName, _main.Training.Config.ValFraction);
            _main.Training.DatasetYaml = s.DataYaml;
            _main.MarkDirty(); // split 이 기록됨
            var warn = s.SplitBySample ? "" : "\n\n주의: 샘플 ID 가 없어 이미지 단위로 분할했습니다. 같은 샘플의 프레임이 train/val 에 섞이면 성능이 과대평가됩니다. 폴더 단위로 이미지를 추가하면 폴더명이 샘플 ID 가 됩니다.";
            MessageBox.Show($"train {s.TrainImages}장/{s.TrainBoxes}박스, val {s.ValImages}장/{s.ValBoxes}박스\n{s.DataYaml}{warn}", "내보내기 완료");
            _main.Status = $"YOLO 데이터셋 내보냄: {dlg.FolderName}";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "내보내기 실패", MessageBoxButton.OK, MessageBoxImage.Error); }
    }
}
