using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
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

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(NextImageCommand), nameof(PrevImageCommand), nameof(AutoLabelCommand), nameof(ProposeCandidatesCommand), nameof(RedetectRoiCommand), nameof(ResetRoiCommand))]
    private ImageItem? _currentImage;
    /// <summary>캔버스에 표시되는 비트맵(전처리가 켜져 있으면 ROI 크롭 + 배경 보정 + 대비 적용본).</summary>
    [ObservableProperty] private BitmapSource? _currentBitmap;
    /// <summary>표시 비트맵의 원점이 원본 이미지에서 어디인지. 박스 좌표는 항상 원본 기준.</summary>
    [ObservableProperty] private Point _viewOffset;
    [ObservableProperty] private string _roiText = "";
    [ObservableProperty] private BoxAnnotation? _selectedBox;
    [ObservableProperty] private LabelClass? _selectedClass;
    [ObservableProperty] private double _zoom = 1.0;
    [ObservableProperty] private string _classSummary = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(AutoLabelCommand), nameof(ProposeCandidatesCommand), nameof(ExportYoloCommand))]
    private bool _isBusy;
    /// <summary>프로젝트의 전처리 설정(바인딩용). 프로젝트가 바뀌면 교체된다.</summary>
    [ObservableProperty] private PreprocessSettings _pre;

    public BackgroundMode[] BackgroundModes { get; } = Enum.GetValues<BackgroundMode>();
    public DeadRule[] DeadRules { get; } = Enum.GetValues<DeadRule>();

    /// <summary>현재 이미지의 박스를 클래스별로 나눈 라이브 뷰(하단 갤러리 스트립). 이미지나 클래스가 바뀌면 다시 만든다.</summary>
    public ObservableCollection<ClassBin> GalleryBins { get; } = [];

    /// <summary>갤러리 썸네일 더블클릭 → 뷰가 캔버스를 그 박스로 이동/확대한다.</summary>
    public event EventHandler<BoxAnnotation>? BoxActivated;

    public int LabeledCount => Images.Count(i => i.Boxes.Count > 0 || i.IsDone);
    public int TotalBoxes => Images.Sum(i => i.Boxes.Count);

    // 현재 이미지의 원본 픽셀과 전처리(대비 제외) 결과. 후보 박스·대비 조절에 재사용한다.
    private ImageUtils.RgbBuffer? _raw;
    private ImageUtils.RgbBuffer? _corrected;
    private PixelRect _currentRoi;
    private int _renderVersion;

    public LabelingViewModel(MainViewModel main)
    {
        _main = main;
        _pre = main.Project.Preprocess;
        _auto = main.Project.AutoLabel;
        _auto.PropertyChanged += OnAutoChanged;
        HookSettings(_pre);
        Images.CollectionChanged += (_, _) => NotifyCounts();
    }

    public void LoadFromProject(LabelProject p)
    {
        Images.Clear();
        foreach (var i in p.Images) { HookBoxes(i); Images.Add(i); }
        Classes.Clear();
        foreach (var c in p.Classes.OrderBy(c => c.Id)) Classes.Add(c);
        SelectedClass = Classes.FirstOrDefault();
        if (!ReferenceEquals(Pre, p.Preprocess)) { UnhookSettings(Pre); Pre = p.Preprocess; HookSettings(Pre); }
        AttachAuto(p.AutoLabel);
        _undo.Clear();
        CurrentImage = Images.FirstOrDefault();
        RebuildBins();   // CurrentImage 가 바뀌지 않았어도 클래스 목록이 바뀌었을 수 있다
        RebuildGallery();
        UpdateSummary();
    }

    // ---------- 갤러리 스트립 ----------

    private ClassBinSet? _binSet;

    private void RebuildBins()
    {
        _binSet?.Dispose(); _binSet = null;
        GalleryBins.Clear();
        if (CurrentImage is null) return;
        _binSet = new ClassBinSet(Classes.Prepend(UnlabeledClass), CurrentImage.Boxes);
        foreach (var b in _binSet.Bins) GalleryBins.Add(b);
    }

    /// <summary>썸네일 칸 한 변(화면 단위). 썸네일은 원본 픽셀이라 바꿔도 다시 만들지 않는다.</summary>
    [ObservableProperty] private double _thumbnailSize = 72;
    /// <summary>false(기본) = 모든 썸네일을 같은 배율로, true = 박스마다 칸에 꽉 차게.</summary>
    [ObservableProperty] private bool _fitThumbnails;

    partial void OnFitThumbnailsChanged(bool value) => RefreshAllThumbnails();

    /// <summary>같은 배율 보기에서 한 칸이 담는 원본 픽셀 수. 0 이면 아직 정하지 않았다.</summary>
    private int _thumbnailWindowPx;
    /// <summary>대표 세포 크기의 약 2배(원본 px). 캔버스 자동 확대의 기본 배율에 쓴다. 0 이면 아직 박스가 없다.</summary>
    public int CellWindowPx => _thumbnailWindowPx;

    /// <summary>
    /// 프로젝트 전체 박스 긴 변의 중앙값으로 배율을 정한다(프레임을 넘겨도 배율이 거의 일정하게).
    /// 뭉치나 파편으로 판정된 박스는 세포 크기가 아니므로 뺀다.
    /// </summary>
    private int ComputeThumbnailWindow()
    {
        var notCell = Classes.Where(c => c.Role == ViabilityRole.None).Select(c => c.Id).ToHashSet();
        var all = Images.SelectMany(i => i.Boxes).ToList();
        var cells = all.Where(b => !notCell.Contains(b.ClassId)).ToList();
        var sides = (cells.Count > 0 ? cells : all).Select(b => Math.Max(b.Width, b.Height)).Order().ToList();
        return sides.Count == 0 ? 0 : Math.Max(8, (int)Math.Ceiling(sides[sides.Count / 2] * BoxThumbnailer.WindowPerCell));
    }

    /// <summary>배율을 다시 정하고 현재 이미지의 썸네일을 모두 만든다.</summary>
    private void RefreshAllThumbnails()
    {
        _thumbnailWindowPx = ComputeThumbnailWindow();
        if (CurrentImage != null) RefreshThumbnails(CurrentImage.Boxes);
    }

    /// <summary>현재 표시 비트맵 기준으로 박스 썸네일을 (다시) 만든다.</summary>
    private void RefreshThumbnails(IEnumerable<BoxAnnotation> boxes)
    {
        if (_thumbnailWindowPx == 0) _thumbnailWindowPx = ComputeThumbnailWindow();
        var bmp = CurrentBitmap; var off = ViewOffset; var window = FitThumbnails ? 0 : _thumbnailWindowPx;
        foreach (var b in boxes)
            (b.Thumbnail, b.ThumbnailShrunk) = bmp is null ? (null, false) : BoxThumbnailer.MakeForGallery(bmp, off, b, window);
    }

    partial void OnCurrentImageChanged(ImageItem? oldValue, ImageItem? newValue)
    {
        if (oldValue != null) foreach (var b in oldValue.Boxes) b.Thumbnail = null;   // 썸네일은 현재 이미지 것만 유지
        RebuildBins();
        RebuildGallery();
    }

    /// <summary>갤러리 썸네일 더블클릭: 선택하고 캔버스를 그 박스로 이동.</summary>
    [RelayCommand]
    private void ActivateBox(BoxAnnotation? box)
    {
        if (box is null) return;
        SelectedBox = box;
        BoxActivated?.Invoke(this, box);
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
        if (!ReferenceEquals(s, CurrentImage?.Boxes)) return;
        if (!_bulkEdit && e.Action == NotifyCollectionChangedAction.Add && e.NewItems != null) RefreshThumbnails(e.NewItems.OfType<BoxAnnotation>());
        if (!_bulkEdit) RebuildGallery();
    }

    private void NotifyCounts()
    {
        OnPropertyChanged(nameof(LabeledCount));
        OnPropertyChanged(nameof(TotalBoxes));
    }

    partial void OnCurrentImageChanged(ImageItem? value)
    {
        SelectedBox = null;
        _raw = null; _corrected = null;
        if (value is null) { CurrentBitmap = null; ViewOffset = new Point(); RoiText = ""; ClassSummary = ""; return; }
        try
        {
            var bmp = ImageUtils.LoadBitmap(value.Path);
            if (value.Width == 0) { value.Width = bmp.PixelWidth; value.Height = bmp.PixelHeight; }
            _raw = ImageUtils.ToBgr24(bmp);
            _ = RerenderAsync();
        }
        catch (Exception ex)
        {
            CurrentBitmap = null;
            _main.Status = $"이미지 로드 실패: {ex.Message}";
        }
        UpdateSummary();
    }

    /// <summary>여러 박스를 한꺼번에 넣고 뺄 때 갤러리를 매번 다시 만들지 않도록 잠시 끈다.</summary>
    private bool _bulkEdit;

    private void UpdateSummary()
    {
        if (_bulkEdit) return;
        UpdateStats();
        ClassSummary = FrameStats;
    }

    // ---------- 전처리 ----------

    private void HookSettings(PreprocessSettings s) => s.PropertyChanged += OnPreChanged;
    private void UnhookSettings(PreprocessSettings s) => s.PropertyChanged -= OnPreChanged;

    private void OnPreChanged(object? sender, PropertyChangedEventArgs e)
    {
        _main.MarkDirty();
        switch (e.PropertyName)
        {
            case nameof(PreprocessSettings.ContrastGain):
                RerenderContrastOnly();
                return;
            case nameof(PreprocessSettings.CandidateSensitivity):
            case nameof(PreprocessSettings.CandidateMinSizePx):
            case nameof(PreprocessSettings.CandidateMaxSizePx):
            case nameof(PreprocessSettings.CandidatePaddingPx):
            case nameof(PreprocessSettings.DeadRule):
            case nameof(PreprocessSettings.BrightCoreMin):
            case nameof(PreprocessSettings.DeadBlueRatioDelta):
            case nameof(PreprocessSettings.DeadRedDrop):
                return;   // 후보 박스 제안 시에만 쓰인다
            case nameof(PreprocessSettings.TileSizePx):
            case nameof(PreprocessSettings.TileOverlap):
            case nameof(PreprocessSettings.TileMinBoxVisible):
                return;   // 내보내기 시에만 쓰인다
            case nameof(PreprocessSettings.RoiMarginPx):
                foreach (var i in Images) i.Roi = null;   // 여백이 바뀌면 모든 ROI 를 다시 검출
                break;
            case nameof(PreprocessSettings.MedianFrames):
            case nameof(PreprocessSettings.CellDiameterPx):
                _main.Preprocess.ClearCache();
                break;
        }
        _ = RerenderAsync();
    }

    /// <summary>같은 샘플(SampleId, 없으면 같은 폴더)의 프레임 경로. SampleMedian 배경에 쓰인다.</summary>
    private (string Key, List<string> Frames) SampleFramesOf(ImageItem img)
    {
        if (!string.IsNullOrWhiteSpace(img.SampleId))
            return ("sample:" + img.SampleId, Images.Where(i => i.SampleId == img.SampleId).Select(i => i.Path).ToList());
        var dir = Path.GetDirectoryName(img.Path) ?? "";
        return ("dir:" + dir, Images.Where(i => string.Equals(Path.GetDirectoryName(i.Path), dir, StringComparison.OrdinalIgnoreCase)).Select(i => i.Path).ToList());
    }

    private async Task RerenderAsync()
    {
        var raw = _raw; var img = CurrentImage;
        if (raw is null || img is null) return;
        var ver = ++_renderVersion;
        var pipeline = _main.Preprocess; var settings = Pre;
        var (key, frames) = SampleFramesOf(img);
        var storedRoi = img.Roi;
        IsBusy = true;
        try
        {
            var (res, view) = await Task.Run(() =>
            {
                var r = pipeline.Run(raw, storedRoi, key, frames);
                var v = settings.Enabled ? Preprocessor.EnhanceContrast(r.Image, settings.ContrastGain) : r.Image;
                return (r, ImageUtils.FromBgr24(v));
            });
            if (ver != _renderVersion) return;   // 그 사이 다른 이미지/설정으로 바뀜
            if (settings.Enabled && settings.AutoRoi && img.Roi is null) { img.Roi = res.Roi; _main.MarkDirty(); }
            _corrected = res.Image; _currentRoi = res.Roi;
            CurrentBitmap = view;
            ViewOffset = new Point(res.Roi.X, res.Roi.Y);
            RefreshAllThumbnails();
            var full = res.Roi.X == 0 && res.Roi.Y == 0 && res.Roi.Width == raw.Width && res.Roi.Height == raw.Height;
            RoiText = !settings.Enabled ? "전처리 꺼짐(원본)"
                : (full ? "ROI: 전체" : $"ROI: {res.Roi}") + (res.BackgroundCorrected ? $" | 배경 {settings.Background}" : " | 배경 보정 없음");
        }
        catch (Exception ex) { if (ver == _renderVersion) _main.Status = $"전처리 실패: {ex.Message}"; }
        finally { if (ver == _renderVersion) IsBusy = false; }
    }

    private void RerenderContrastOnly()
    {
        var c = _corrected; if (c is null || !Pre.Enabled) return;
        var gain = Pre.ContrastGain;
        var ver = _renderVersion;
        Task.Run(() => ImageUtils.FromBgr24(Preprocessor.EnhanceContrast(c, gain))).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully || ver != _renderVersion) return;
            CurrentBitmap = t.Result;
            if (CurrentImage != null) RefreshThumbnails(CurrentImage.Boxes);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private bool HasImage() => CurrentImage != null;

    [RelayCommand(CanExecute = nameof(HasImage))]
    private void RedetectRoi()
    {
        if (CurrentImage is null) return;
        CurrentImage.Roi = null;
        if (!Pre.Enabled) Pre.Enabled = true; else if (!Pre.AutoRoi) Pre.AutoRoi = true; else _ = RerenderAsync();
    }

    /// <summary>현재 이미지의 ROI 를 전체로 고정한다(벽 검출이 틀렸을 때).</summary>
    [RelayCommand(CanExecute = nameof(HasImage))]
    private void ResetRoi()
    {
        if (CurrentImage is null || _raw is null) return;
        CurrentImage.Roi = PixelRect.Full(_raw.Width, _raw.Height);
        _main.MarkDirty();
        _ = RerenderAsync();
    }

    private bool CanPropose() => CurrentImage != null && !IsBusy;

    /// <summary>
    /// 후보가 이미 판정한 세포와 같은 것인지. 크기를 고쳤거나 손으로 그린 박스와도 맞도록 세 가지 중 하나면 같은 것으로 본다:
    /// 후보 중심이 판정 박스 안, IoU 0.3 이상, 후보 면적의 절반 이상이 판정 박스들로 덮임(판정한 세포들을 하나로 묶은 덩어리 후보).
    /// </summary>
    public static bool IsAlreadyJudged(Detection d, IReadOnlyList<BoxAnnotation> judged)
    {
        double cx = (d.X1 + d.X2) / 2.0, cy = (d.Y1 + d.Y2) / 2.0, covered = 0;
        foreach (var b in judged)
        {
            if (cx >= b.X && cx <= b.X + b.Width && cy >= b.Y && cy <= b.Y + b.Height) return true;
            var inter = Math.Max(0, Math.Min(d.X2, b.X + b.Width) - Math.Max(d.X1, b.X)) * Math.Max(0, Math.Min(d.Y2, b.Y + b.Height) - Math.Max(d.Y1, b.Y));
            if (inter >= 0.3 * (d.Area + b.Width * b.Height - inter)) return true;
            covered += inter;
        }
        return covered >= 0.5 * d.Area;
    }

    /// <summary>배경 편차 블롭으로 후보 박스를 제안한다(점선). 기존 미확정 예측은 지우고 다시 만들며, 판정한 세포는 건너뛴다.</summary>
    [RelayCommand(CanExecute = nameof(CanPropose))]
    private async Task ProposeCandidatesAsync()
    {
        var img = CurrentImage; var src = _corrected; var roi = _currentRoi;
        if (img is null || src is null) return;
        var d = Pre.CellDiameterPx; var k = Pre.CandidateSensitivity;
        var minSize = Pre.CandidateMinSizePx; var maxSize = Pre.CandidateMaxSizePx; var padding = Pre.CandidatePaddingPx;
        if (minSize > 0 && maxSize > 0 && minSize > maxSize)
        {
            MessageBox.Show($"후보 박스 최소 크기({minSize:F0}px)가 최대 크기({maxSize:F0}px)보다 큽니다. 값을 고쳐 주세요.", "후보 박스 크기", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // 규칙에 따라 FindCandidates 에 넘길 임계값을 정한다(밝은 중심 > 색 > 고리 회복 순으로 우선)
        var rule = Pre.DeadRule;
        var blueDelta = rule == DeadRule.BlueRatio ? Pre.DeadBlueRatioDelta : 0; var redDrop = Pre.DeadRedDrop;
        var brightMin = rule == DeadRule.BrightCore ? Pre.BrightCoreMin : 0;
        var ids = ClassIds();
        IsBusy = true;
        try
        {
            var (dets, cinfo) = await Task.Run(() =>
            {
                var found = Preprocessor.FindCandidates(src, d, k, out var ci, ids.live, ids.dead, ids.cluster, ids.debris, blueDelta, redDrop, brightMin, minSize, maxSize, padding);
                return (PreprocessPipeline.FromRoi(found, roi), ci);
            });
            if (CurrentImage != img) return;
            var judged = img.Boxes.Where(IsLabeled).ToList();
            var skipped = dets.RemoveAll(x => IsAlreadyJudged(x, judged));
            _bulkEdit = true;
            try
            {
                foreach (var b in img.Boxes.Where(b => b.IsPredicted).ToList()) img.Boxes.Remove(b);
                AddPredicted(img, dets, asUnlabeled: true);   // 클래스는 사람이 정한다. 규칙의 추정은 숨겨서 저장만 한다.
            }
            finally { _bulkEdit = false; }
            RefreshAllThumbnails();
            RebuildGallery(); UpdateSummary();
            SelectedBox = GalleryItems.FirstOrDefault(b => !IsLabeled(b)) ?? GalleryItems.FirstOrDefault();   // 판정한 박스를 덮어쓰지 않게
            var sizeNote = cinfo.AutoSize ? $"세포 크기 약 {cinfo.CellSizePx:F0}px 로 자동 추정" : $"세포 크기 {cinfo.CellSizePx:F0}px(설정값)";
            var splitNote = cinfo.Split > 0 ? $", 붙은 덩어리 {cinfo.Split}개 분리" : "";
            if (skipped > 0) splitNote += $", 이미 판정한 세포 {skipped}개 건너뜀";
            if (minSize > 0 || maxSize > 0)
                splitNote += $", 크기 제한 {(minSize > 0 ? $"{minSize:F0}" : "자동")}~{(maxSize > 0 ? $"{maxSize:F0}" : "자동")}px";
            _main.Status = $"후보 박스 {dets.Count}개 제안 (점선). {sizeNote}{splitNote}. 숫자키로 판정하세요 (F1: 단축키).";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "후보 박스 실패", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { IsBusy = false; }
    }

    private (int live, int dead, int cluster, int debris) ClassIds()
    {
        int Find(string name, int fallback) => Classes.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Id ?? fallback;
        var live = Classes.FirstOrDefault(c => c.Role == ViabilityRole.Live)?.Id ?? Find("live", 0);
        var dead = Classes.FirstOrDefault(c => c.Role == ViabilityRole.Dead)?.Id ?? Find("dead", live);
        return (live, dead, Find("cluster", live), Find("debris", live));
    }

    /// <summary>
    /// 제안 박스를 점선으로 추가한다. asUnlabeled 면 클래스 없이(미확정) 만들고 추정 클래스는 SuggestedClassId 에만 남긴다.
    /// </summary>
    private void AddPredicted(ImageItem img, IEnumerable<Detection> dets, bool asUnlabeled)
    {
        var colors = Classes.ToDictionary(c => c.Id, c => c.ColorHex);
        foreach (var d in dets)
            img.Boxes.Add(new BoxAnnotation
            {
                X = d.X1, Y = d.Y1, Width = d.Width, Height = d.Height,
                ClassId = asUnlabeled ? BoxAnnotation.Unlabeled : d.ClassId, SuggestedClassId = d.ClassId,
                ColorHex = asUnlabeled ? BoxAnnotation.UnlabeledColor : colors.GetValueOrDefault(d.ClassId, "#FFFFFF"),
                IsPredicted = true, Confidence = d.Score,
            });
    }

    // ---------- 이미지 추가 ----------

    [RelayCommand]
    private void AddImages()
    {
        var dlg = new OpenFileDialog
        {
            ClientGuid = DialogIds.LabelImages, Multiselect = true, Title = "이미지 추가",
            Filter = "이미지|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff|모든 파일|*.*",
        };
        if (dlg.ShowDialog() != true) return;
        AddPaths(dlg.FileNames, sampleId: "");
    }

    [RelayCommand]
    private void AddFolder()
    {
        var dlg = new OpenFolderDialog { ClientGuid = DialogIds.LabelImages, Title = "이미지 폴더 추가 (하위 폴더명이 샘플 ID 가 됩니다)" };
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
        if (added > 0) { _main.MarkDirty(); _main.Preprocess.ClearCache(); CurrentImage ??= Images.FirstOrDefault(); }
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

    /// <summary>라벨링을 마치고 학습 화면으로 넘어간다.</summary>
    [RelayCommand]
    private void GoToTraining() => _main.Screen = 1;

    // ---------- 박스 편집 ----------

    [RelayCommand]
    private void SelectClass(object? param)
    {
        var id = param switch { int i => i, string s when int.TryParse(s, out var v) => v, _ => -1 };
        var cls = Classes.FirstOrDefault(c => c.Id == id);
        if (cls is null) return;
        SelectedClass = cls;
        // 선택된 박스가 있으면 그 박스의 클래스를 바꾼다(되돌리기 가능)
        if (SelectedBox != null) ChangeClass(new BoxDropArgs([SelectedBox], cls));
    }

    [RelayCommand]
    private void ClearBoxes()
    {
        if (CurrentImage is null || CurrentImage.Boxes.Count == 0) return;
        if (MessageBox.Show("현재 이미지의 박스를 모두 지울까요?", "확인", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        CurrentImage.Boxes.Clear();
        SelectedBox = null;
        RebuildGallery(); UpdateSummary();
    }

    [RelayCommand]
    private void AcceptPredicted()
    {
        if (CurrentImage is null) return;
        // 클래스가 있는 제안(모델 자동 라벨)만 확정한다. 미확정 박스는 사람이 판정해야 한다.
        var confirmed = CurrentImage.Boxes.Where(b => b.IsPredicted && !b.IsUnlabeled).ToList();
        foreach (var b in confirmed) b.IsPredicted = false;
        if (confirmed.Count > 0) PushUndo($"예측 {confirmed.Count}개 확정", () => { foreach (var b in confirmed) b.IsPredicted = true; });
        AfterLabelsChanged();
        var left = CurrentImage.Boxes.Count(b => b.IsUnlabeled);
        _main.Status = $"예측 {confirmed.Count}개 확정" + (left > 0 ? $" (미확정 {left}개는 숫자키로 판정해야 합니다)" : "");
    }

    [RelayCommand]
    private void RemovePredicted()
    {
        if (CurrentImage is null) return;
        _bulkEdit = true;
        try { foreach (var b in CurrentImage.Boxes.Where(b => b.IsPredicted).ToList()) CurrentImage.Boxes.Remove(b); }
        finally { _bulkEdit = false; }
        RebuildGallery(); UpdateSummary();
    }

    [RelayCommand]
    private void ToggleDone()
    {
        if (CurrentImage is null) return;
        CurrentImage.IsDone = !CurrentImage.IsDone;
        _main.MarkDirty(); NotifyCounts();
        if (CurrentImage.IsDone && CanNext()) NextImage();
    }

    /// <summary>캔버스에서 박스 크기를 바꾼 뒤: 썸네일을 새로 만들고 Ctrl+Z 로 되돌릴 수 있게 한다. 갤러리 순서는 바꾸지 않는다.</summary>
    public void OnBoxResized(BoxAnnotation box, Rect before)
    {
        PushUndo("박스 크기 변경", () =>
        {
            box.X = before.X; box.Y = before.Y; box.Width = before.Width; box.Height = before.Height;
            if (CurrentImage?.Boxes.Contains(box) == true) RefreshThumbnails([box]);
        });
        RefreshThumbnails([box]);
        AfterLabelsChanged();
        _main.Status = $"박스 크기 {before.Width:F0} × {before.Height:F0} → {box.Width:F0} × {box.Height:F0} px (Ctrl+Z: 되돌리기)";
    }

    public void OnBoxCreated(BoxAnnotation box) { /* 캔버스가 Boxes 에 직접 추가 → CollectionChanged 로 처리됨 */ }

    // ---------- 내보내기 ----------

    private bool CanExport() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportYoloAsync()
    {
        var dlg = new OpenFolderDialog { ClientGuid = DialogIds.Dataset, Title = "YOLO 데이터셋 출력 폴더 선택" };
        if (dlg.ShowDialog() != true) return;
        IsBusy = true;
        try
        {
            FlushToProject(_main.Project);
            var project = _main.Project; var outDir = dlg.FolderName; var valFrac = _main.Training.Config.ValFraction;
            var pipeline = _main.Preprocess; var pre = Pre;
            var frameMap = Images.ToDictionary(i => i, SampleFramesOf);
            var tiles = pre.TileSizePx > 0 ? new YoloExporter.TileOptions(pre.TileSizePx, pre.TileOverlap, pre.TileMinBoxVisible) : null;
            if (tiles != null && _main.Training.Config.ImageSize != tiles.Size)
                _main.Training.Config.ImageSize = tiles.Size;   // 학습 imgsz 를 타일 크기에 맞춰 축소가 일어나지 않게 한다
            var s = await Task.Run(() => YoloExporter.Export(project, outDir, valFrac, transform: img =>
            {
                if (!pre.Enabled) return new YoloExporter.ExportImage(null, PixelRect.Full(img.Width, img.Height));
                var raw = ImageUtils.ToBgr24(ImageUtils.LoadBitmap(img.Path));
                var (key, frames) = frameMap.TryGetValue(img, out var f) ? f : ("", new List<string>());
                var r = pipeline.Run(raw, img.Roi, key, frames);
                if (pre.AutoRoi && img.Roi is null) img.Roi = r.Roi;
                var full = r.Roi.Width == raw.Width && r.Roi.Height == raw.Height;
                return full && !r.BackgroundCorrected ? new YoloExporter.ExportImage(null, r.Roi) : new YoloExporter.ExportImage(r.Image, r.Roi);
            }, tiles: tiles));
            _main.Training.DatasetYaml = s.DataYaml;
            _main.MarkDirty(); // split 이 기록됨
            var warn = s.ValImages == 0 ? "\n\n주의: 검증용(val) 이미지가 없어 이대로는 학습이 시작되지 않습니다. 이미지를 한 장 이상 더 라벨링한 뒤 다시 내보내세요."
                : s.SplitByTile ? "\n\n주의: 라벨링한 이미지가 한 장뿐이라 그 이미지의 타일 일부를 검증용으로 뗐습니다. 학습은 되지만 같은 이미지로 채점하므로 mAP 는 실제보다 높게 나옵니다. 다른 샘플의 이미지를 더 라벨링하는 것이 좋습니다."
                : s.SplitBySample ? "" : "\n\n주의: 샘플 ID 가 없어 이미지 단위로 분할했습니다. 같은 샘플의 프레임이 train/val 에 섞이면 성능이 과대평가됩니다. 폴더 단위로 이미지를 추가하면 폴더명이 샘플 ID 가 됩니다.";
            var preNote = pre.Enabled ? "\n\n전처리(ROI 크롭 + 배경 보정) 적용본을 PNG 로 저장했고 라벨은 ROI 기준으로 변환했습니다. 추론 탭도 같은 전처리를 거칩니다." : "";
            var unlabeled = Images.Where(i => i.Boxes.Count > 0 || i.IsDone).Sum(i => i.Boxes.Count(b => b.IsUnlabeled));
            if (unlabeled > 0) warn += $"\n\n주의: 미확정 박스 {unlabeled}개는 내보내지 않았습니다. 그 세포들은 학습에서 '배경'으로 취급되어 모델이 세포를 놓치도록 배웁니다. 판정하거나 지운 뒤 다시 내보내세요.";
            var predicted = Images.Where(i => i.Boxes.Count > 0 || i.IsDone).Sum(i => i.Boxes.Count(b => b.IsPredicted && !b.IsUnlabeled));
            var predictedImages = Images.Count(i => i.Boxes.Any(b => b.IsPredicted && !b.IsUnlabeled));
            if (predicted > 0) warn += $"\n\n주의: 확정하지 않은 예측 박스 {predicted}개(이미지 {predictedImages}장)는 내보내지 않았습니다. 그 세포들은 학습에서 '배경'으로 취급되어 모델이 세포를 놓치도록 배웁니다. 이미지마다 검토한 뒤 '예측 확정'(Enter)을 누르고 다시 내보내세요.";
            if (s.SkippedClasses is { Count: > 0 } sk)
                warn += $"\n\n라벨이 없는 클래스({string.Join(", ", sk)})는 데이터셋에서 뺐습니다. 이 모델은 그 클래스를 찾지 않습니다. 필요하면 라벨링한 뒤 다시 내보내고 학습하세요.";
            var tileNote = s.TileSize > 0 ? $"\n\n원본 {s.SourceImages}장을 {s.TileSize}px 타일(겹침 {pre.TileOverlap:P0})로 잘라 저장했습니다. 학습 입력 크기를 {s.TileSize} 로 맞췄습니다." : "";
            MessageBox.Show($"train {s.TrainImages}장/{s.TrainBoxes}박스, val {s.ValImages}장/{s.ValBoxes}박스\n{s.DataYaml}{tileNote}{preNote}{warn}", "내보내기 완료");
            _main.Status = $"YOLO 데이터셋 내보냄: {dlg.FolderName}";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "내보내기 실패", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { IsBusy = false; }
    }
}
