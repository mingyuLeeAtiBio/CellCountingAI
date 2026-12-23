using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using CellCounting.Models;
using CellCounting.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace CellCounting.ViewModels;

public sealed partial class TrainingViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly PythonRunner _runner = new();
    private CancellationTokenSource? _cts;

    public TrainingConfig Config { get; } = new();

    [ObservableProperty] private string _pythonExe = AppPaths.DefaultPython();
    [ObservableProperty] private string _mlDir = AppPaths.FindMlDir();
    [ObservableProperty] private string _datasetYaml = "";
    [ObservableProperty] private string _outputDir = Path.Combine(AppPaths.FindMlDir(), "runs");
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StartDetectorCommand), nameof(StartClassifierCommand), nameof(StopCommand), nameof(CheckEnvCommand))]
    private bool _isRunning;
    [ObservableProperty] private string _stage = "대기";
    [ObservableProperty] private int _currentEpoch;
    [ObservableProperty] private int _totalEpochs;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _lastOnnxPath = "";
    [ObservableProperty] private string _lastMetrics = "";
    /// <summary>설정 칸에서 검출기와 생/사 분류기 중 어느 쪽을 보고 있는지.</summary>
    [ObservableProperty] private bool _classifierMode;
    /// <summary>환경 점검 결과에서 읽은 GPU 상태(상단 바 표시). null = 아직 점검하지 않음.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(GpuText))] private bool? _gpuAvailable;
    public string GpuText => GpuAvailable switch { true => "GPU 사용 가능", false => "GPU 없음 (CPU 학습)", _ => "GPU 확인 전" };
    /// <summary>방금 만든 모델 파일 이름(없으면 안내 문구).</summary>
    public string LastOnnxName => string.IsNullOrEmpty(LastOnnxPath) ? "아직 만든 모델이 없습니다" : Path.GetFileName(LastOnnxPath);
    public bool HasOnnx => !string.IsNullOrEmpty(LastOnnxPath);
    partial void OnLastOnnxPathChanged(string value) { OnPropertyChanged(nameof(LastOnnxName)); OnPropertyChanged(nameof(HasOnnx)); }

    public ObservableCollection<double> LossValues { get; } = [];
    public ObservableCollection<double> MapValues { get; } = [];
    public ObservableCollection<string> Log { get; } = [];

    public string[] BaseModelChoices { get; } =
    [
        "yolo11n.pt", "yolo11s.pt", "yolo11m.pt",   // Ultralytics (AGPL-3.0: 상용 배포 시 라이선스 확인)
        "yolo26n.pt", "yolo26s.pt",                 // end-to-end(NMS-free) export
    ];

    public TrainingViewModel(MainViewModel main) { _main = main; }

    private bool CanStart() => !IsRunning;
    private bool CanStop() => IsRunning;

    [RelayCommand]
    private void BrowsePython()
    {
        var dlg = new OpenFileDialog { ClientGuid = DialogIds.Python, Filter = "python.exe|python.exe|모든 파일|*.*", Title = "Python 실행 파일 선택" };
        if (dlg.ShowDialog() == true) PythonExe = dlg.FileName;
    }

    [RelayCommand]
    private void BrowseDataset()
    {
        var dlg = new OpenFileDialog { ClientGuid = DialogIds.Dataset, Filter = "data.yaml|*.yaml;*.yml", Title = "YOLO data.yaml 선택" };
        if (dlg.ShowDialog() == true) DatasetYaml = dlg.FileName;
    }

    [RelayCommand]
    private void BrowseOutput()
    {
        var dlg = new OpenFolderDialog { ClientGuid = DialogIds.TrainOutput, Title = "학습 결과 출력 폴더" };
        if (dlg.ShowDialog() == true) OutputDir = dlg.FolderName;
    }

    /// <summary>Python/PyTorch/CUDA 가용성 점검.</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task CheckEnvAsync() => RunScriptAsync("check_env.py", [], "환경 점검");

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task StartDetectorAsync()
    {
        if (!File.Exists(DatasetYaml))
        {
            MessageBox.Show("data.yaml 을 지정하세요. 라벨링 탭에서 'YOLO 내보내기'를 하면 자동으로 채워집니다.", "데이터셋 없음");
            return Task.CompletedTask;
        }
        var inv = CultureInfo.InvariantCulture;
        return RunScriptAsync("train_detector.py",
        [
            "--data", DatasetYaml,
            "--model", Config.BaseModel,
            "--epochs", Config.Epochs.ToString(inv),
            "--imgsz", Config.ImageSize.ToString(inv),
            "--batch", Config.BatchSize.ToString(inv),
            "--project", OutputDir,
            "--name", Config.RunName,
        ], "검출기 학습");
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task StartClassifierAsync()
    {
        if (!File.Exists(DatasetYaml))
        {
            MessageBox.Show("data.yaml 을 지정하세요.", "데이터셋 없음");
            return Task.CompletedTask;
        }
        var inv = CultureInfo.InvariantCulture;
        return RunScriptAsync("train_classifier.py",
        [
            "--data", DatasetYaml,
            "--epochs", Config.ClassifierEpochs.ToString(inv),
            "--patch", Config.PatchSize.ToString(inv),
            "--project", OutputDir,
            "--name", Config.RunName + "_cls",
        ], "분류기 학습");
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop() { _cts?.Cancel(); _runner.Stop(); }

    [RelayCommand]
    private void UseInInference()
    {
        if (!File.Exists(LastOnnxPath)) { MessageBox.Show("내보낸 ONNX 가 없습니다."); return; }
        if (IsClassifierModel(LastOnnxPath))
            _main.Inference.ClassifierPath = LastOnnxPath;
        else
            _main.Inference.DetectorPath = LastOnnxPath;
        _main.Inference.LoadModelsCommand.Execute(null);
        _main.Status = $"측정에 사용할 모델로 지정: {Path.GetFileName(LastOnnxPath)}";
    }

    [RelayCommand]
    private void ClearLog() => Log.Clear();

    private static bool IsClassifierModel(string path)
        => path.EndsWith("_cls.onnx", StringComparison.OrdinalIgnoreCase) || path.Contains("classifier", StringComparison.OrdinalIgnoreCase);

    /// <summary>방금 학습한 검출기를 라벨링 탭의 자동 라벨(P) 모델로 지정한다. 추론 탭은 건드리지 않는다.</summary>
    [RelayCommand]
    private void UseInLabeling()
    {
        if (!File.Exists(LastOnnxPath)) { MessageBox.Show("내보낸 ONNX 가 없습니다."); return; }
        if (IsClassifierModel(LastOnnxPath)) { MessageBox.Show("자동 라벨에는 검출기 모델이 필요합니다. 방금 만든 것은 분류기입니다."); return; }
        _main.Labeling.Auto.DetectorPath = LastOnnxPath;
        _main.Status = $"자동 라벨 모델로 지정: {LastOnnxPath}";
    }

    private async Task RunScriptAsync(string scriptName, string[] args, string stageName)
    {
        var script = Path.Combine(MlDir, scriptName);
        if (!File.Exists(script)) { MessageBox.Show($"스크립트가 없습니다: {script}", "오류"); return; }

        IsRunning = true; Stage = stageName; CurrentEpoch = 0; TotalEpochs = 0; Progress = 0;
        LossValues.Clear(); MapValues.Clear(); LastMetrics = "";
        AppendLog($"==== {stageName} 시작: {PythonExe} {scriptName} {string.Join(' ', args)}");
        _cts = new CancellationTokenSource();
        var ui = Application.Current.Dispatcher;
        try
        {
            var code = await _runner.RunAsync(PythonExe, script, args,
                log => ui.BeginInvoke(() => AppendLog(log)),
                ev => ui.BeginInvoke(() => HandleEvent(ev)),
                _cts.Token);
            AppendLog($"==== 종료 코드 {code}");
            Stage = code == 0 ? "완료" : (_cts.IsCancellationRequested ? "중단됨" : "실패");
        }
        finally { IsRunning = false; _cts.Dispose(); _cts = null; }
    }

    private void HandleEvent(JsonElement ev)
    {
        var type = ev.TryGetProperty("event", out var t) ? t.GetString() : null;
        switch (type)
        {
            case "status":
                Stage = ev.GetProperty("message").GetString() ?? Stage;
                if (Stage.Contains("CUDA 사용 가능: True")) GpuAvailable = true; else if (Stage.Contains("CUDA 사용 가능: False")) GpuAvailable = false;
                AppendLog("[status] " + Stage);
                break;
            case "epoch":
                CurrentEpoch = ev.GetProperty("epoch").GetInt32();
                TotalEpochs = ev.TryGetProperty("epochs", out var te) ? te.GetInt32() : TotalEpochs;
                if (ev.TryGetProperty("loss", out var l) && l.ValueKind == JsonValueKind.Number) LossValues.Add(l.GetDouble());
                if (ev.TryGetProperty("map50", out var m) && m.ValueKind == JsonValueKind.Number) MapValues.Add(m.GetDouble());
                else if (ev.TryGetProperty("val_acc", out var a) && a.ValueKind == JsonValueKind.Number) MapValues.Add(a.GetDouble());
                Progress = TotalEpochs > 0 ? 100.0 * CurrentEpoch / TotalEpochs : 0;
                LastMetrics = ev.ToString();
                break;
            case "done":
                if (ev.TryGetProperty("onnx", out var o) && o.ValueKind == JsonValueKind.String) LastOnnxPath = o.GetString() ?? "";
                AppendLog($"[done] ONNX: {LastOnnxPath}");
                if (ev.TryGetProperty("metrics", out var mm)) LastMetrics = mm.ToString();
                break;
            case "error":
                AppendLog("[error] " + (ev.TryGetProperty("message", out var em) ? em.GetString() : ev.ToString()));
                break;
            default:
                AppendLog(ev.ToString());
                break;
        }
    }

    private void AppendLog(string line)
    {
        Log.Add(line);
        while (Log.Count > 2000) Log.RemoveAt(0);
    }
}
