using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using CellCounting.Models;
using CellCounting.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace CellCounting.ViewModels;

public sealed partial class InferenceViewModel : ObservableObject
{
    private static readonly string[] ImageExts = [".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff"];
    private readonly MainViewModel _main;

    public OnnxDetector? Detector { get; private set; }
    public OnnxPatchClassifier? Classifier { get; private set; }

    [ObservableProperty] private string _detectorPath = "";
    [ObservableProperty] private string _classifierPath = "";
    [ObservableProperty] private bool _useClassifier;
    [ObservableProperty] private bool _preferGpu = true;
    [ObservableProperty] private float _confThreshold = 0.25f;
    [ObservableProperty] private float _nmsIoU = 0.5f;
    /// <summary>포함 관계 중복 제거 임계값(겹침 / 작은 박스 면적). 0 이면 끔.</summary>
    [ObservableProperty] private float _nmsContainment = 0.6f;
    /// <summary>크기 필터 사용 여부.</summary>
    [ObservableProperty] private bool _sizeFilterEnabled = true;
    /// <summary>크기 필터의 기준 박스 크기(px). 0 이면 프레임의 세포 박스 중앙값으로 자동 결정.</summary>
    [ObservableProperty] private double _sizeReferencePx;
    /// <summary>마지막 추론의 후처리 요약(크기 필터 기준과 제거 수).</summary>
    [ObservableProperty] private string _postFilterText = "";
    [ObservableProperty] private string _modelInfo = "모델 없음";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RunCurrentCommand), nameof(RunFolderCommand))]
    private bool _isBusy;

    [ObservableProperty] private string _imagePath = "";
    [ObservableProperty] private BitmapSource? _currentBitmap;
    [ObservableProperty] private BoxAnnotation? _selectedBox;
    [ObservableProperty] private BitmapSource? _selectedPreview;
    [ObservableProperty] private string _selectedInfo = "";
    [ObservableProperty] private double _zoom = 1.0;
    [ObservableProperty] private CountResult _result = new();
    [ObservableProperty] private double _inferenceMs;
    [ObservableProperty] private CountResult _aggregate = new();
    /// <summary>마지막 프레임의 배율 설명(자동 보정 여부, 벽 간 px).</summary>
    [ObservableProperty] private string _calibrationText = "";

    public ObservableCollection<BoxAnnotation> Detections { get; } = [];
    public ObservableCollection<FrameRow> Frames { get; } = [];

    public CaptureSettings Capture => _main.Project.Capture;
    public IReadOnlyList<LabelClass> Classes => _main.Labeling.Classes;

    public sealed record FrameRow(string File, int Live, int Dead, int Other, double Viability, double ConcentrationPerMl, double Ms)
    {
        /// <summary>프레임 전체 경로와 일괄 추론 때의 검출 결과. 행을 선택하면 다시 추론하지 않고 이 값을 그대로 보여 준다(표의 숫자와 화면이 항상 일치).</summary>
        public string Path { get; init; } = "";
        public IReadOnlyList<Detection> Detections { get; init; } = [];
        public CountResult? Count { get; init; }
        public int SpanPx { get; init; }
        public string FilterNote { get; init; } = "";
    }

    /// <summary>일괄 결과 표에서 선택한 행. 선택하면 그 프레임과 검출 박스를 화면에 표시한다.</summary>
    [ObservableProperty] private FrameRow? _selectedFrame;

    partial void OnSelectedFrameChanged(FrameRow? value)
    {
        if (value is null || string.IsNullOrEmpty(value.Path)) return;
        try
        {
            ImagePath = value.Path;
            CurrentBitmap = ImageUtils.LoadBitmap(value.Path);
            ShowDetections(value.Detections.ToList());
            if (value.Count != null) Result = value.Count;
            InferenceMs = value.Ms;
            _lastFilterNote = value.FilterNote;
            UpdateCalibrationText(value.SpanPx);
            _main.Status = $"{value.File}: 검출 {value.Detections.Count}개 (일괄 추론 결과)";
        }
        catch (Exception ex) { _main.Status = $"프레임 표시 실패: {ex.Message}"; }
    }

    public InferenceViewModel(MainViewModel main)
    {
        _main = main;
        _main.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.Project)) OnPropertyChanged(nameof(Capture)); };
    }

    [RelayCommand]
    private void BrowseDetector()
    {
        var dlg = new OpenFileDialog { Filter = "ONNX 모델|*.onnx", Title = "검출기 ONNX 선택" };
        if (dlg.ShowDialog() == true) DetectorPath = dlg.FileName;
    }

    [RelayCommand]
    private void BrowseClassifier()
    {
        var dlg = new OpenFileDialog { Filter = "ONNX 모델|*.onnx", Title = "분류기 ONNX 선택" };
        if (dlg.ShowDialog() == true) { ClassifierPath = dlg.FileName; UseClassifier = true; }
    }

    [RelayCommand]
    private void LoadModels()
    {
        try
        {
            Detector?.Dispose(); Detector = null;
            Classifier?.Dispose(); Classifier = null;
            if (!string.IsNullOrWhiteSpace(DetectorPath))
                Detector = new OnnxDetector(DetectorPath, PreferGpu) { ConfThreshold = ConfThreshold, NmsIoU = NmsIoU };
            if (UseClassifier && !string.IsNullOrWhiteSpace(ClassifierPath))
                Classifier = new OnnxPatchClassifier(ClassifierPath);
            ModelInfo = Detector is null ? "모델 없음"
                : $"검출기: {Path.GetFileName(DetectorPath)} | 입력 {Detector.InputSize}px | {Detector.Provider} | {(Detector.SupportsBatch ? "타일 묶음 실행" : "타일 개별 실행(구형 내보내기)")}"
                  + (Classifier != null ? $" | 분류기 {Classifier.PatchSize}px" : "");
            _main.Status = ModelInfo;
        }
        catch (Exception ex)
        {
            ModelInfo = "로드 실패";
            MessageBox.Show(ex.Message, "모델 로드 실패", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// 전처리(ROI 크롭 + 배경 보정, 프로젝트 설정) → 검출(+선택적 2단계 분류). 백그라운드 스레드에서 호출 가능.
    /// 반환 박스는 원본 프레임 좌표이며 Roi 는 실제로 검출한 영역(농도 환산의 프레임 면적), SpanPx 는 벽 간 거리(배율 자동 보정)다.
    /// </summary>
    public (List<Detection> Dets, PixelRect Roi, int SpanPx) RunPipeline(BitmapSource bitmap, PixelRect? storedRoi = null,
        string? sampleKey = null, IReadOnlyList<string>? sampleFrames = null)
    {
        if (Detector is null) throw new InvalidOperationException("검출기가 로드되지 않았습니다.");
        Detector.ConfThreshold = ConfThreshold; Detector.NmsIoU = NmsIoU;
        Detector.NmsContainment = NmsContainment;
        Detector.ContainmentGroup = DetectionFilters.ContainmentGroups(Classes);
        var raw = ImageUtils.ToBgr24(bitmap);
        var pre = _main.Preprocess.Run(raw, storedRoi, sampleKey, sampleFrames);
        var dets = Detector.Detect(pre.Image);
        var note = "";
        if (SizeFilterEnabled)
        {
            var f = DetectionFilters.BySize(dets, Classes, SizeReferencePx);
            dets = f.Kept;
            note = f.ReferencePx <= 0 ? "크기 필터: 세포 검출이 적어 적용 안 함"
                : $"크기 필터: 기준 {f.ReferencePx:F0}px ({(f.Auto ? "자동" : "수동")}), {f.Removed}개 제거";
        }
        _lastFilterNote = note;
        if (Classifier != null) dets = Classifier.Reclassify(pre.Image, dets);
        return (PreprocessPipeline.FromRoi(dets, pre.Roi), pre.Roi, pre.ChannelSpanPx);
    }

    private volatile string _lastFilterNote = "";

    private void UpdateCalibrationText(int spanPx)
    {
        _lastSpanPx = spanPx;
        PostFilterText = _lastFilterNote;
        var um = CountingService.EffectiveMicronsPerPixel(Capture, spanPx);
        CalibrationText = CountingService.IsAutoCalibrated(Capture, spanPx)
            ? $"배율 {um:F4} µm/px (채널 높이 {Capture.ChannelHeightMicrons:F0} µm ÷ 벽 간 {spanPx} px 자동 보정)"
            : Capture.ChannelHeightMicrons > 0
                ? $"배율 {um:F4} µm/px (수동값. 벽을 찾지 못해 자동 보정 불가)"
                : $"배율 {um:F4} µm/px (수동값. 채널 높이를 입력하면 자동 보정)";
    }

    [RelayCommand]
    private void BrowseImage()
    {
        var dlg = new OpenFileDialog { Filter = "이미지|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff", Title = "추론할 이미지" };
        if (dlg.ShowDialog() != true) return;
        ImagePath = dlg.FileName;
        try { CurrentBitmap = ImageUtils.LoadBitmap(ImagePath); SelectedBox = null; Detections.Clear(); Result = new CountResult(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "이미지 로드 실패"); }
    }

    private bool CanRun() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunCurrentAsync()
    {
        if (CurrentBitmap is null) { MessageBox.Show("이미지를 먼저 여세요."); return; }
        if (Detector is null) { MessageBox.Show("모델을 먼저 불러오세요."); return; }
        IsBusy = true;
        try
        {
            var bmp = CurrentBitmap;
            var sw = Stopwatch.StartNew();
            var (dets, roi, span) = await Task.Run(() => RunPipeline(bmp));
            sw.Stop();
            InferenceMs = sw.Elapsed.TotalMilliseconds;
            ShowDetections(dets);
            Result = CountingService.Count(dets, Classes, Capture, roi.Width, roi.Height, span);
            UpdateCalibrationText(span);
            _main.Status = $"검출 {dets.Count}개, {InferenceMs:F0} ms";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "추론 실패", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunFolderAsync()
    {
        if (Detector is null) { MessageBox.Show("모델을 먼저 불러오세요."); return; }
        var dlg = new OpenFolderDialog { Title = "프레임 폴더 선택 (모든 이미지에 대해 카운트)" };
        if (dlg.ShowDialog() != true) return;
        await RunFolderAsync(dlg.FolderName);
    }

    /// <summary>폴더의 모든 이미지를 추론해 일괄 결과 표를 채운다(시작 인수 --dir 에서도 호출).</summary>
    public async Task RunFolderAsync(string folder)
    {
        if (Detector is null) { MessageBox.Show("모델을 먼저 불러오세요."); return; }
        var files = Directory.EnumerateFiles(folder)
            .Where(f => ImageExts.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count == 0) { MessageBox.Show("이미지가 없습니다."); return; }

        IsBusy = true; SelectedFrame = null; Frames.Clear();
        try
        {
            var results = new List<CountResult>();
            var folderKey = folder;   // SampleMedian 모드: 폴더의 프레임들로 배경 중앙값
            foreach (var f in files)
            {
                var bmp = ImageUtils.LoadBitmap(f);
                var sw = Stopwatch.StartNew();
                var (dets, roi, span) = await Task.Run(() => RunPipeline(bmp, null, folderKey, files));
                sw.Stop();
                var r = CountingService.Count(dets, Classes, Capture, roi.Width, roi.Height, span);
                UpdateCalibrationText(span);
                results.Add(r);
                Frames.Add(new FrameRow(Path.GetFileName(f), r.Live, r.Dead, r.Other, r.Viability, r.ConcentrationPerMl, sw.Elapsed.TotalMilliseconds)
                { Path = f, Detections = dets, Count = r, SpanPx = span, FilterNote = _lastFilterNote });
                _main.Status = $"{Frames.Count}/{files.Count} 처리 중...";
            }
            Aggregate = CountingService.Aggregate(results);
            SelectedFrame = Frames.FirstOrDefault();   // 완료되면 첫 프레임을 바로 보여 준다
            _main.Status = $"{files.Count}프레임 완료: 생존율 {Aggregate.Viability:P1}, 농도 {Aggregate.ConcentrationPerMl:0.00E+00} cells/mL";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "일괄 추론 실패", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void ExportCsv()
    {
        if (Frames.Count == 0) { MessageBox.Show("내보낼 결과가 없습니다."); return; }
        var dlg = new SaveFileDialog { Filter = "CSV|*.csv", FileName = "counts.csv" };
        if (dlg.ShowDialog() != true) return;
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder("file,live,dead,other,viability,concentration_per_ml,ms\n");
        foreach (var r in Frames)
            sb.Append(inv, $"{r.File},{r.Live},{r.Dead},{r.Other},{r.Viability:F4},{r.ConcentrationPerMl:E3},{r.Ms:F1}\n");
        sb.Append(inv, $"TOTAL,{Aggregate.Live},{Aggregate.Dead},{Aggregate.Other},{Aggregate.Viability:F4},{Aggregate.ConcentrationPerMl:E3},\n");
        File.WriteAllText(dlg.FileName, sb.ToString(), Encoding.UTF8);
        _main.Status = $"CSV 저장: {dlg.FileName}";
    }

    private void ShowDetections(List<Detection> dets)
    {
        SelectedBox = null;
        Detections.Clear();
        var colors = Classes.ToDictionary(c => c.Id, c => c.ColorHex);
        var bmp = CurrentBitmap;
        // 목록은 위→아래, 왼쪽→오른쪽 순서(화면에서 찾기 쉽게)
        foreach (var d in dets.OrderBy(d => (int)(d.Y1 / 64)).ThenBy(d => d.X1))
        {
            var box = new BoxAnnotation
            {
                X = d.X1, Y = d.Y1, Width = d.Width, Height = d.Height,
                ClassId = d.ClassId, ColorHex = colors.GetValueOrDefault(d.ClassId, "#FFFFFF"), Confidence = d.Score,
            };
            if (bmp != null) box.Thumbnail = BoxThumbnailer.Make(bmp, new Point(0, 0), box, ListThumbnailPx);
            Detections.Add(box);
        }
    }

    private const int ListThumbnailPx = 56;
    private const int PreviewPx = 320;

    /// <summary>클릭한 박스의 확대 이미지(주변 여유 100% 포함)와 설명. 캔버스·검출 목록 어느 쪽에서 선택해도 갱신된다.</summary>
    partial void OnSelectedBoxChanged(BoxAnnotation? value)
    {
        if (value is null || CurrentBitmap is null) { SelectedPreview = null; SelectedInfo = ""; return; }
        SelectedPreview = BoxThumbnailer.Make(CurrentBitmap, new Point(0, 0), value, PreviewPx, margin: 1.0);
        var name = Classes.FirstOrDefault(c => c.Id == value.ClassId)?.Name ?? $"class {value.ClassId}";
        var um = CountingService.EffectiveMicronsPerPixel(Capture, _lastSpanPx);
        SelectedInfo = $"{name}  신뢰도 {value.Confidence:F2}\n크기 {value.Width:F0}×{value.Height:F0} px (약 {Math.Max(value.Width, value.Height) * um:F1} µm)\n위치 ({value.CenterX:F0}, {value.CenterY:F0})";
    }

    private int _lastSpanPx;
}
