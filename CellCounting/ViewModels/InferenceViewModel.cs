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
    [ObservableProperty] private string _modelInfo = "모델 없음";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RunCurrentCommand), nameof(RunFolderCommand))]
    private bool _isBusy;

    [ObservableProperty] private string _imagePath = "";
    [ObservableProperty] private BitmapSource? _currentBitmap;
    [ObservableProperty] private BoxAnnotation? _selectedBox;
    [ObservableProperty] private double _zoom = 1.0;
    [ObservableProperty] private CountResult _result = new();
    [ObservableProperty] private double _inferenceMs;
    [ObservableProperty] private CountResult _aggregate = new();

    public ObservableCollection<BoxAnnotation> Detections { get; } = [];
    public ObservableCollection<FrameRow> Frames { get; } = [];

    public CaptureSettings Capture => _main.Project.Capture;
    public IReadOnlyList<LabelClass> Classes => _main.Labeling.Classes;

    public sealed record FrameRow(string File, int Live, int Dead, int Other, double Viability, double ConcentrationPerMl, double Ms);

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
                : $"검출기: {Path.GetFileName(DetectorPath)} | 입력 {Detector.InputSize}px | {Detector.Provider}"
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
    /// 반환 박스는 원본 프레임 좌표이며 Roi 는 실제로 검출한 영역(농도 환산의 프레임 면적)이다.
    /// </summary>
    public (List<Detection> Dets, PixelRect Roi) RunPipeline(BitmapSource bitmap, PixelRect? storedRoi = null,
        string? sampleKey = null, IReadOnlyList<string>? sampleFrames = null)
    {
        if (Detector is null) throw new InvalidOperationException("검출기가 로드되지 않았습니다.");
        Detector.ConfThreshold = ConfThreshold; Detector.NmsIoU = NmsIoU;
        var raw = ImageUtils.ToBgr24(bitmap);
        var pre = _main.Preprocess.Run(raw, storedRoi, sampleKey, sampleFrames);
        var dets = Detector.Detect(pre.Image);
        if (Classifier != null) dets = Classifier.Reclassify(pre.Image, dets);
        return (PreprocessPipeline.FromRoi(dets, pre.Roi), pre.Roi);
    }

    [RelayCommand]
    private void BrowseImage()
    {
        var dlg = new OpenFileDialog { Filter = "이미지|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff", Title = "추론할 이미지" };
        if (dlg.ShowDialog() != true) return;
        ImagePath = dlg.FileName;
        try { CurrentBitmap = ImageUtils.LoadBitmap(ImagePath); Detections.Clear(); Result = new CountResult(); }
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
            var (dets, roi) = await Task.Run(() => RunPipeline(bmp));
            sw.Stop();
            InferenceMs = sw.Elapsed.TotalMilliseconds;
            ShowDetections(dets);
            Result = CountingService.Count(dets, Classes, Capture, roi.Width, roi.Height);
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
        var files = Directory.EnumerateFiles(dlg.FolderName)
            .Where(f => ImageExts.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count == 0) { MessageBox.Show("이미지가 없습니다."); return; }

        IsBusy = true; Frames.Clear();
        try
        {
            var results = new List<CountResult>();
            var folderKey = dlg.FolderName;   // SampleMedian 모드: 폴더의 프레임들로 배경 중앙값
            foreach (var f in files)
            {
                var bmp = ImageUtils.LoadBitmap(f);
                var sw = Stopwatch.StartNew();
                var (dets, roi) = await Task.Run(() => RunPipeline(bmp, null, folderKey, files));
                sw.Stop();
                var r = CountingService.Count(dets, Classes, Capture, roi.Width, roi.Height);
                results.Add(r);
                Frames.Add(new FrameRow(Path.GetFileName(f), r.Live, r.Dead, r.Other, r.Viability, r.ConcentrationPerMl, sw.Elapsed.TotalMilliseconds));
                _main.Status = $"{Frames.Count}/{files.Count} 처리 중...";
            }
            Aggregate = CountingService.Aggregate(results);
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
        Detections.Clear();
        var colors = Classes.ToDictionary(c => c.Id, c => c.ColorHex);
        foreach (var d in dets)
            Detections.Add(new BoxAnnotation
            {
                X = d.X1, Y = d.Y1, Width = d.Width, Height = d.Height,
                ClassId = d.ClassId, ColorHex = colors.GetValueOrDefault(d.ClassId, "#FFFFFF"), Confidence = d.Score,
            });
    }
}
