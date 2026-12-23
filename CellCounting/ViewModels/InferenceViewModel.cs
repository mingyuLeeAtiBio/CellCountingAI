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

/// <summary>측정 화면: 샘플 이미지 목록을 추론해 생존율과 농도를 낸다.</summary>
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
    /// <summary>상단 바에 보이는 현재 모델 이름(파일 이름). 모델이 없으면 "모델 없음".</summary>
    [ObservableProperty] private string _modelName = "모델 없음";
    [ObservableProperty] private bool _hasModel;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RunCurrentCommand), nameof(RunFolderCommand), nameof(RunCommand), nameof(CaptureCommand))]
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
    /// <summary>캔버스에 검출 박스를 그릴지(박스 숨기기 버튼).</summary>
    [ObservableProperty] private bool _showBoxes = true;

    public ObservableCollection<BoxAnnotation> Detections { get; } = [];
    /// <summary>샘플 이미지 목록(대기 + 완료).</summary>
    public ObservableCollection<FrameRow> Frames { get; } = [];
    /// <summary>추론을 마친 샘플만(결과 표).</summary>
    public ObservableCollection<FrameRow> DoneFrames { get; } = [];

    public CaptureSettings Capture => _main.Project.Capture;
    public IReadOnlyList<LabelClass> Classes => _main.Labeling.Classes;

    /// <summary>샘플 이미지 한 장. 추론 전에는 '대기', 끝나면 그때의 검출 결과를 그대로 들고 있어 다시 고르면 재추론 없이 보여 준다(표의 숫자와 화면이 항상 일치).</summary>
    public sealed partial class FrameRow(string path) : ObservableObject
    {
        public string Path { get; } = path;
        public string File { get; } = System.IO.Path.GetFileName(path);
        /// <summary>목록과 표에 보이는 이름(확장자 제외).</summary>
        public string Name { get; } = System.IO.Path.GetFileNameWithoutExtension(path);

        [ObservableProperty, NotifyPropertyChangedFor(nameof(IsDone), nameof(StateText), nameof(Live), nameof(Dead), nameof(Other), nameof(Viability), nameof(ConcentrationPerMl))]
        private CountResult? _count;
        public IReadOnlyList<Detection> Detections { get; set; } = [];
        public int SpanPx { get; set; }
        public string FilterNote { get; set; } = "";
        public double Ms { get; set; }
        /// <summary>자동 측정: 바로 앞 프레임에서 이 프레임까지 세포가 화면(채널 방향 길이)의 몇 배를 흘렀는가. 못 쟀으면 null.</summary>
        [ObservableProperty, NotifyPropertyChangedFor(nameof(ShiftText))] private double? _shiftFraction;
        public string ShiftText => ShiftFraction is { } f ? (f * 100).ToString("F0", CultureInfo.InvariantCulture) + "%" : "-";

        public bool IsDone => Count != null;
        public string StateText => Count is null ? "대기" : Count.Total == 0 ? "세포 없음" : (Count.Viability * 100).ToString("F1", CultureInfo.InvariantCulture) + "%";
        public int Live => Count?.Live ?? 0;
        public int Dead => Count?.Dead ?? 0;
        public int Other => Count?.Other ?? 0;
        public double Viability => Count?.Viability ?? 0;
        public double ConcentrationPerMl => Count?.ConcentrationPerMl ?? double.NaN;
    }

    /// <summary>목록에서 고른 샘플. 고르면 그 이미지와 (있으면) 검출 결과를 화면에 표시한다.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CurrentName))] private FrameRow? _selectedFrame;

    /// <summary>큰 생존율 숫자(% 제외). 셀 세포가 없으면 "-".</summary>
    public string ViabilityText => Result.Total > 0 ? (Result.Viability * 100).ToString("F1", CultureInfo.InvariantCulture) : "-";
    public string ViabilityUnit => Result.Total > 0 ? "%" : "";
    public string AggregateViabilityText => Aggregate.Total > 0 ? (Aggregate.Viability * 100).ToString("F1", CultureInfo.InvariantCulture) + "%" : "-";
    partial void OnResultChanged(CountResult value) { OnPropertyChanged(nameof(ViabilityText)); OnPropertyChanged(nameof(ViabilityUnit)); }
    partial void OnAggregateChanged(CountResult value) => OnPropertyChanged(nameof(AggregateViabilityText));

    public string CurrentName => IsLive ? "실시간 화면" : IsAutoMeasuring && SelectedFrame is null ? "자동 측정" : SelectedFrame?.Name ?? "이미지 없음";
    public int PendingCount => Frames.Count(f => !f.IsDone);
    public string ProgressText => Frames.Count == 0 ? "" : $"{DoneFrames.Count} / {Frames.Count} 완료";
    public string RunText => IsBusy ? "추론 중..." : Frames.Count == 0 ? "추론 실행" : PendingCount > 0 ? $"남은 {PendingCount}장 추론 실행" : "전체 다시 추론";
    public string DetectionText => IsLive ? "'촬영해서 측정'을 누르면 이 화면을 찍어 셉니다"
        : SelectedFrame is { IsDone: true } ? $"검출 {Detections.Count}개 · 신뢰도 {ConfThreshold.ToString("0.##", CultureInfo.InvariantCulture)} 이상"
        : SelectedFrame is null ? "왼쪽에서 이미지를 추가하세요" : "아직 추론하지 않았습니다";

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(RunText));

    private void RefreshSummary()
    {
        var done = Frames.Where(f => f.IsDone).ToList();
        if (!done.SequenceEqual(DoneFrames)) { DoneFrames.Clear(); foreach (var f in done) DoneFrames.Add(f); }
        Aggregate = CountingService.Aggregate(DoneFrames.Select(f => f.Count!).ToList());
        OnPropertyChanged(nameof(PendingCount)); OnPropertyChanged(nameof(ProgressText)); OnPropertyChanged(nameof(RunText)); OnPropertyChanged(nameof(DetectionText));
    }

    partial void OnSelectedFrameChanged(FrameRow? value)
    {
        if (value != null && IsLive) IsLive = false;   // 저장된 이미지를 고르면 실시간 화면을 멈추고 그 이미지를 보여 준다
        if (value is null && IsLive) { ImagePath = ""; SelectedBox = null; Detections.Clear(); Result = new CountResult(); OnPropertyChanged(nameof(DetectionText)); return; }
        ShowFrame(value);
    }

    private void ShowFrame(FrameRow? value)
    {
        if (value is null) { ImagePath = ""; CurrentBitmap = null; SelectedBox = null; Detections.Clear(); Result = new CountResult(); OnPropertyChanged(nameof(DetectionText)); return; }
        try
        {
            ImagePath = value.Path;
            CurrentBitmap = ImageUtils.LoadBitmap(value.Path);
            ShowDetections(value.Detections.ToList());
            Result = value.Count ?? new CountResult();
            InferenceMs = value.Ms;
            _lastFilterNote = value.FilterNote;
            if (value.IsDone) UpdateCalibrationText(value.SpanPx);
        }
        catch (Exception ex) { _main.Status = $"이미지 표시 실패: {ex.Message}"; }
        OnPropertyChanged(nameof(DetectionText));
    }

    public InferenceViewModel(MainViewModel main)
    {
        _main = main;
        _main.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.Project)) OnPropertyChanged(nameof(Capture)); };
    }

    [RelayCommand]
    private void BrowseDetector()
    {
        var dlg = new OpenFileDialog { ClientGuid = DialogIds.Model, Filter = "ONNX 모델|*.onnx", Title = "검출기 ONNX 선택" };
        if (dlg.ShowDialog() == true) DetectorPath = dlg.FileName;
    }

    [RelayCommand]
    private void BrowseClassifier()
    {
        var dlg = new OpenFileDialog { ClientGuid = DialogIds.Model, Filter = "ONNX 모델|*.onnx", Title = "분류기 ONNX 선택" };
        if (dlg.ShowDialog() == true) { ClassifierPath = dlg.FileName; UseClassifier = true; }
    }

    [RelayCommand]
    private void LoadModels()
    {
        try
        {
            var (det, cls) = CreateModels(DetectorPath, UseClassifier ? ClassifierPath : "", PreferGpu);
            SetModels(det, cls);
            _main.Status = ModelInfo;
            SaveSettings();
        }
        catch (Exception ex)
        {
            SetModels(null, null); ModelInfo = "로드 실패";
            MessageBox.Show(ex.Message, "모델 로드 실패", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static (OnnxDetector?, OnnxPatchClassifier?) CreateModels(string detectorPath, string classifierPath, bool preferGpu)
    {
        OnnxDetector? det = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(detectorPath)) det = new OnnxDetector(detectorPath, preferGpu);
            var cls = string.IsNullOrWhiteSpace(classifierPath) ? null : new OnnxPatchClassifier(classifierPath);
            return (det, cls);
        }
        catch { det?.Dispose(); throw; }
    }

    private void SetModels(OnnxDetector? detector, OnnxPatchClassifier? classifier)
    {
        Detector?.Dispose(); Classifier?.Dispose();
        Detector = detector; Classifier = classifier;
        if (Detector != null) { Detector.ConfThreshold = ConfThreshold; Detector.NmsIoU = NmsIoU; }
        ModelInfo = Detector is null ? "모델 없음"
            : $"검출기: {Path.GetFileName(DetectorPath)} | 입력 {Detector.InputSize}px | {Detector.Provider} | {(Detector.SupportsBatch ? "타일 묶음 실행" : "타일 개별 실행(구형 내보내기)")}"
              + (Classifier != null ? $" | 분류기 {Classifier.PatchSize}px" : "");
        HasModel = Detector != null;
        ModelName = Detector is null ? "모델 없음" : Path.GetFileName(DetectorPath);
    }

    // ---------- 앱을 다시 켜도 남는 설정 ----------

    /// <summary>설정 파일 경로. null 이면 저장도 복원도 하지 않는다(테스트, 설정 파일을 쓰지 않는 실행).</summary>
    public string? SettingsPath { get; set; }

    public MeasureSettings ToSettings() => new()
    {
        DetectorPath = DetectorPath, ClassifierPath = ClassifierPath, UseClassifier = UseClassifier, PreferGpu = PreferGpu,
        ConfThreshold = ConfThreshold, NmsIoU = NmsIoU, NmsContainment = NmsContainment,
        SizeFilterEnabled = SizeFilterEnabled, SizeReferencePx = SizeReferencePx,
        CaptureFolder = CaptureFolder, AutoIntervalMs = AutoIntervalMs, AutoMaxCount = AutoMaxCount,
    };

    /// <summary>지금 설정을 설정 파일에 쓴다(모델을 불러왔을 때와 앱을 닫을 때).</summary>
    public void SaveSettings() { if (SettingsPath != null && !_restoring) AppSettings.Save(ToSettings(), SettingsPath); }

    private bool _restoring;
    /// <summary>바꾸면 바로 저장하는 값. 앱이 닫는 절차 없이 끝나도(강제 종료, 디버깅 중지) 마지막 값이 남는다.</summary>
    private static readonly HashSet<string> SavedOnChange =
    [
        nameof(ConfThreshold), nameof(NmsIoU), nameof(NmsContainment), nameof(SizeFilterEnabled), nameof(SizeReferencePx),
        nameof(CaptureFolder), nameof(AutoIntervalMs), nameof(AutoMaxCount),
    ];

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (SettingsPath is null || _restoring || e.PropertyName is null || !SavedOnChange.Contains(e.PropertyName)) return;
        try { SaveSettings(); } catch (Exception) { /* 저장 실패(디스크, 권한)로 화면 조작이 막히면 안 된다. 닫을 때 다시 저장한다. */ }
    }

    private void ApplySettings(MeasureSettings st)
    {
        DetectorPath = st.DetectorPath; ClassifierPath = st.ClassifierPath; UseClassifier = st.UseClassifier; PreferGpu = st.PreferGpu;
        ConfThreshold = st.ConfThreshold; NmsIoU = st.NmsIoU; NmsContainment = st.NmsContainment;
        SizeFilterEnabled = st.SizeFilterEnabled; SizeReferencePx = st.SizeReferencePx;
        if (!string.IsNullOrWhiteSpace(st.CaptureFolder)) CaptureFolder = st.CaptureFolder;
        AutoIntervalMs = st.AutoIntervalMs; AutoMaxCount = st.AutoMaxCount;
    }

    /// <summary>
    /// 지난번 설정을 되살리고, 그때 쓰던 모델 파일이 아직 있으면 다시 불러온다.
    /// 모델 준비는 몇 초 걸릴 수 있어 백그라운드에서 한다(창이 먼저 뜬다). 모델을 불러왔으면 true.
    /// </summary>
    public async Task<bool> RestoreSettingsAsync()
    {
        if (SettingsPath is null || AppSettings.Load(SettingsPath) is not { } st) return false;
        _restoring = true;   // 되살리는 중간 상태가 파일을 덮어쓰지 않게 한다
        try { ApplySettings(st); } finally { _restoring = false; }

        if (string.IsNullOrWhiteSpace(DetectorPath)) return false;
        if (!File.Exists(DetectorPath)) { _main.Status = $"지난번에 쓰던 모델 파일이 없습니다: {DetectorPath}"; return false; }
        var classifier = UseClassifier && File.Exists(ClassifierPath) ? ClassifierPath : "";
        var path = DetectorPath; var gpu = PreferGpu;
        IsBusy = true; ModelInfo = "모델 불러오는 중..."; _main.Status = $"지난번에 쓰던 모델을 불러오는 중: {Path.GetFileName(path)}";
        try
        {
            var (det, cls) = await Task.Run(() => CreateModels(path, classifier, gpu));
            if (DetectorPath != path || Detector != null) { det?.Dispose(); cls?.Dispose(); return Detector != null; }   // 그 사이 사용자가 다른 모델을 골랐다
            SetModels(det, cls);
            _main.Status = ModelInfo;
            return true;
        }
        catch (Exception ex)
        {
            SetModels(null, null); ModelInfo = "로드 실패";
            _main.Status = $"지난번에 쓰던 모델을 불러오지 못했습니다: {ex.Message}";
            return false;
        }
        finally { IsBusy = false; }
    }

    /// <summary>
    /// 전처리(ROI 크롭 + 배경 보정, 프로젝트 설정) → 검출(+선택적 2단계 분류). 백그라운드 스레드에서 호출 가능.
    /// 반환 박스는 원본 프레임 좌표이며 Roi 는 실제로 검출한 영역(농도 환산의 프레임 면적), SpanPx 는 벽 간 거리(배율 자동 보정)다.
    /// </summary>
    public (List<Detection> Dets, PixelRect Roi, int SpanPx) RunPipeline(BitmapSource bitmap, PixelRect? storedRoi = null,
        string? sampleKey = null, IReadOnlyList<string>? sampleFrames = null)
        => RunPipeline(ImageUtils.ToBgr24(bitmap), storedRoi, sampleKey, sampleFrames).Result;

    /// <summary>메모리의 프레임을 바로 추론한다. 후처리 요약(Note)을 함께 돌려주므로 여러 프레임을 이어서 처리해도 섞이지 않는다.</summary>
    public ((List<Detection> Dets, PixelRect Roi, int SpanPx) Result, string Note) RunPipeline(ImageUtils.RgbBuffer frame, PixelRect? storedRoi = null,
        string? sampleKey = null, IReadOnlyList<string>? sampleFrames = null)
    {
        if (Detector is null) throw new InvalidOperationException("검출기가 로드되지 않았습니다.");
        var options = new DetectionRunner.Options
        {
            ConfThreshold = ConfThreshold, NmsIoU = NmsIoU, NmsContainment = NmsContainment,
            SizeFilter = SizeFilterEnabled, SizeReferencePx = SizeReferencePx,
        };
        var r = DetectionRunner.Run(Detector, Classifier, _main.Preprocess, Classes, options, frame, storedRoi, sampleKey, sampleFrames);
        _lastFilterNote = r.FilterNote;
        return ((r.Detections, r.Roi, r.SpanPx), r.FilterNote);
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

    // ---------- 샘플 목록 ----------

    /// <summary>이미지를 목록에 대기 상태로 추가한다(이미 있는 파일은 건너뜀). 처음 추가한 것을 고른다.</summary>
    public int AddSamples(IEnumerable<string> paths)
    {
        var have = Frames.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        FrameRow? first = null; var added = 0;
        foreach (var p in paths.Select(Path.GetFullPath))
        {
            if (!ImageExts.Contains(Path.GetExtension(p).ToLowerInvariant()) || !have.Add(p)) continue;
            var row = new FrameRow(p); Frames.Add(row); first ??= row; added++;
        }
        RefreshSummary();
        if (first != null && SelectedFrame is null) SelectedFrame = first;
        return added;
    }

    [RelayCommand]
    private void BrowseImage()
    {
        var dlg = new OpenFileDialog { ClientGuid = DialogIds.MeasureImages, Filter = "이미지|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff", Title = "측정할 이미지 (여러 장 선택 가능)", Multiselect = true };
        if (dlg.ShowDialog() != true) return;
        var n = AddSamples(dlg.FileNames);
        _main.Status = n == 0 ? "이미 목록에 있는 이미지입니다." : $"이미지 {n}장 추가. '{RunText}'을 누르면 추론합니다.";
    }

    [RelayCommand]
    private void AddFolder()
    {
        var dlg = new OpenFolderDialog { ClientGuid = DialogIds.MeasureImages, Title = "이미지 폴더 선택 (폴더의 모든 이미지를 목록에 추가)" };
        if (dlg.ShowDialog() != true) return;
        var n = AddSamples(ImagesIn(dlg.FolderName));
        _main.Status = n == 0 ? "추가할 이미지가 없습니다." : $"이미지 {n}장 추가.";
    }

    [RelayCommand]
    private void RemoveSample()
    {
        if (SelectedFrame is not { } row || IsBusy) return;
        var i = Frames.IndexOf(row);
        Frames.Remove(row);
        SelectedFrame = Frames.Count == 0 ? null : Frames[Math.Min(i, Frames.Count - 1)];
        RefreshSummary();
    }

    [RelayCommand]
    private void ClearSamples()
    {
        if (IsBusy) return;
        SelectedFrame = null; Frames.Clear(); RefreshSummary();
    }

    private static List<string> ImagesIn(string folder) => Directory.EnumerateFiles(folder)
        .Where(f => ImageExts.Contains(Path.GetExtension(f).ToLowerInvariant()))
        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();

    // ---------- 추론 ----------

    private bool CanRun() => !IsBusy;

    /// <summary>주 버튼: 대기 중인 샘플을 모두 추론한다. 대기가 없으면 전체를 다시 추론한다(설정을 바꾼 뒤).</summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task RunAsync()
    {
        if (Frames.Count == 0) { MessageBox.Show("이미지를 먼저 추가하세요."); return Task.CompletedTask; }
        var targets = Frames.Where(f => !f.IsDone).ToList();
        return RunRowsAsync(targets.Count > 0 ? targets : Frames.ToList());
    }

    /// <summary>지금 보고 있는 이미지만 (다시) 추론한다.</summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task RunCurrentAsync()
    {
        if (SelectedFrame is null) { MessageBox.Show("이미지를 먼저 추가하세요."); return Task.CompletedTask; }
        return RunRowsAsync([SelectedFrame]);
    }

    private async Task RunRowsAsync(List<FrameRow> rows)
    {
        if (Detector is null) { MessageBox.Show("모델을 먼저 불러오세요. 오른쪽 '검출 설정'의 '모델'에서 고르거나, 학습 화면에서 '측정에 사용'을 누르면 됩니다."); return; }
        IsBusy = true;
        try
        {
            // SampleMedian 배경: 같은 폴더의 샘플들을 한 묶음으로 본다
            var byFolder = Frames.GroupBy(f => Path.GetDirectoryName(f.Path) ?? "").ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(f => f.Path).ToList());
            var done = 0;
            foreach (var row in rows)
            {
                var folder = Path.GetDirectoryName(row.Path) ?? "";
                var bmp = ImageUtils.LoadBitmap(row.Path);
                var sw = Stopwatch.StartNew();
                var (dets, roi, span) = await Task.Run(() => RunPipeline(bmp, null, folder, byFolder[folder]));
                sw.Stop();
                row.Detections = dets; row.SpanPx = span; row.FilterNote = _lastFilterNote; row.Ms = sw.Elapsed.TotalMilliseconds;
                row.Count = CountingService.Count(dets, Classes, Capture, roi.Width, roi.Height, span);
                RefreshSummary();
                if (ReferenceEquals(row, SelectedFrame)) ShowFrame(row);
                _main.Status = $"{++done}/{rows.Count} 처리 중...";
            }
            if (SelectedFrame is null || !SelectedFrame.IsDone) SelectedFrame = rows.FirstOrDefault();
            _main.Status = rows.Count == 1
                ? $"{rows[0].Name}: 검출 {rows[0].Detections.Count}개, {rows[0].Ms:F0} ms"
                : $"{rows.Count}장 완료: 생존율 {Aggregate.Viability:P1}, 농도 {Aggregate.ConcentrationPerMl:0.00E+00} cells/mL";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "추론 실패", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunFolderAsync()
    {
        var dlg = new OpenFolderDialog { ClientGuid = DialogIds.MeasureImages, Title = "프레임 폴더 선택 (모든 이미지에 대해 카운트)" };
        if (dlg.ShowDialog() != true) return;
        await RunFolderAsync(dlg.FolderName);
    }

    /// <summary>폴더의 모든 이미지를 목록으로 바꾸고 추론한다(시작 인수 --dir 에서도 호출).</summary>
    public async Task RunFolderAsync(string folder)
    {
        var files = ImagesIn(folder);
        if (files.Count == 0) { MessageBox.Show("이미지가 없습니다."); return; }
        SelectedFrame = null; Frames.Clear();
        AddSamples(files);
        await RunRowsAsync(Frames.ToList());
    }

    [RelayCommand]
    private void ExportCsv()
    {
        if (DoneFrames.Count == 0) { MessageBox.Show("내보낼 결과가 없습니다."); return; }
        var dlg = new SaveFileDialog { ClientGuid = DialogIds.Results, Filter = "CSV|*.csv", FileName = "counts.csv" };
        if (dlg.ShowDialog() != true) return;
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder("file,live,dead,other,viability,concentration_per_ml,ms\n");
        foreach (var r in DoneFrames)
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
