using System.Diagnostics;
using System.IO;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CellCounting.Models;
using CellCounting.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace CellCounting.ViewModels;

/// <summary>
/// 측정 화면의 카메라: 연결 → 실시간 화면 → "촬영해서 측정".
/// 촬영한 프레임은 파일로 저장한 뒤 샘플 목록에 넣어 파일 이미지와 똑같이 다룬다
/// (다시 추론, CSV, 나중에 학습 이미지로 쓰기가 그대로 된다).
/// </summary>
public sealed partial class InferenceViewModel
{
    private readonly Dispatcher _ui = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    private ICameraSource _camera = new BaslerCamera();
    private WriteableBitmap? _liveBitmap;
    private volatile bool _previewPending;
    private volatile bool _live;
    private bool _syncingCamera;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ConnectText)), NotifyCanExecuteChangedFor(nameof(CaptureCommand), nameof(ToggleAutoCommand))]
    private bool _cameraConnected;
    /// <summary>캔버스에 카메라 영상을 계속 보여 주는 중인가.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CurrentName), nameof(DetectionText))] private bool _isLive;
    [ObservableProperty] private string _cameraName = "연결 안 됨";
    [ObservableProperty] private double _exposureUs;
    [ObservableProperty] private double _cameraGain;
    /// <summary>촬영한 이미지를 저장하는 폴더.</summary>
    [ObservableProperty] private string _captureFolder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "CellCounter", "촬영");

    /// <summary>자동 측정 주기(ms): 한 프레임을 찍은 때부터 다음 프레임을 찍을 때까지.</summary>
    [ObservableProperty] private double _autoIntervalMs = 1000;
    /// <summary>자동 측정을 몇 장 찍고 멈출지. 0 이면 중지를 누를 때까지 계속.</summary>
    [ObservableProperty] private int _autoMaxCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AutoText), nameof(CurrentName)), NotifyCanExecuteChangedFor(nameof(CaptureCommand), nameof(ApplyRecommendedIntervalCommand))]
    private bool _isAutoMeasuring;
    /// <summary>촬영은 끝났고 밀린 프레임을 마저 검출하는 중.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AutoText))] private bool _isAutoDraining;
    /// <summary>이번 자동 측정에서 지금까지 찍은 장수.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AutoText))] private int _autoCount;
    /// <summary>그중 검출까지 끝난 장수.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AutoText))] private int _autoDetected;
    private CancellationTokenSource? _autoCts, _autoSkipCts;

    /// <summary>마지막 자동 측정에서 잰 유속 요약(여러 줄). 못 쟀으면 빈 문자열.</summary>
    [ObservableProperty] private string _flowText = "";
    /// <summary>세포가 겹치지도 빠지지도 않는 주기(ms). 못 쟀으면 0.</summary>
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ApplyRecommendedIntervalCommand))] private double _recommendedIntervalMs;

    private bool CanApplyRecommendedInterval() => RecommendedIntervalMs > 0 && !IsAutoMeasuring;
    /// <summary>잰 유속에서 계산한 주기를 자동 측정 주기에 넣는다.</summary>
    [RelayCommand(CanExecute = nameof(CanApplyRecommendedInterval))]
    private void ApplyRecommendedInterval()
    {
        if (!CanApplyRecommendedInterval()) return;
        AutoIntervalMs = RecommendedIntervalMs;
        _main.Status = $"자동 측정 주기를 {RecommendedIntervalMs:F1} ms 로 바꿨습니다";
    }

    private void ShowFlow(FlowEstimator.Summary? flow, int frames)
    {
        if (flow is null)
        {
            RecommendedIntervalMs = 0;
            FlowText = frames < 2 ? "" : "유속을 재지 못했습니다. 연속한 프레임에 같은 세포가 겹쳐 찍혀야 합니다. 주기를 더 짧게 해서 다시 재 보세요.";
            return;
        }
        var text = $"프레임 사이 이동: 평균 {flow.ShiftPx:F0} px (화면의 {flow.ShiftFraction * 100:F0}%)\n유속: {flow.SpeedPxPerMs:F2} px/ms";
        if (double.IsInfinity(flow.RecommendedMs) || flow.ShiftPx < 1)
        {
            RecommendedIntervalMs = 0;
            FlowText = text + "\n세포가 거의 움직이지 않아 주기를 계산할 수 없습니다.";
            return;
        }
        RecommendedIntervalMs = Math.Round(flow.RecommendedMs, 1);
        text += $"\n겹치지 않는 주기: 약 {RecommendedIntervalMs:F1} ms";
        text += $"\n세포별 속도 차이: 약 ±{flow.SpreadPercent:F0}% · 잰 구간 {flow.Measured} / {flow.Pairs}";
        if (flow.Shaky) text += "\n주의: 겹치는 세포가 적어 값이 부정확할 수 있습니다. 화면의 30~50%만 흐르는 짧은 주기로 다시 재면 더 정확합니다.";
        FlowText = text;
    }

    public string ConnectText => CameraConnected ? "연결 끊기" : "카메라 연결";
    public string AutoText => !IsAutoMeasuring ? "자동 측정 시작"
        : IsAutoDraining ? $"남은 검출 건너뛰기 ({AutoDetected} / {AutoCount})"
        : $"자동 측정 중지 (촬영 {AutoCount} · 검출 {AutoDetected})";

    /// <summary>카메라 구현을 바꿔 끼운다(테스트용 가짜 카메라).</summary>
    public void UseCamera(ICameraSource camera)
    {
        DisconnectCamera();
        _camera.Dispose();
        _camera = camera;
    }

    /// <summary>앱을 닫을 때 카메라를 놓아준다(다른 프로그램이 바로 쓸 수 있게).</summary>
    public void ShutdownCamera() { DisconnectCamera(); _camera.Dispose(); }

    [RelayCommand]
    private void ToggleCamera()
    {
        if (CameraConnected) { DisconnectCamera(); _main.Status = "카메라 연결을 끊었습니다."; return; }
        try
        {
            var found = _camera.Find();
            if (found.Count == 0)
            {
                MessageBox.Show("연결된 Basler 카메라를 찾지 못했습니다.\n\n케이블과 전원을 확인하세요. pylon Viewer 같은 다른 프로그램이 카메라를 쓰고 있으면 먼저 닫아야 합니다.",
                    "카메라 없음", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            _camera.PreviewWanted = () => _live && !_previewPending;
            _camera.FrameArrived += OnCameraFrame;
            _camera.ConnectionLost += OnCameraLost;
            _camera.Open(found[0].Serial);
            CameraName = _camera.Name;
            CameraConnected = true;
            SyncCameraValues();
            IsLive = true;
            _main.Status = found.Count > 1 ? $"카메라 연결: {CameraName} (찾은 {found.Count}대 중 첫 번째)" : $"카메라 연결: {CameraName}";
        }
        catch (Exception ex)
        {
            DisconnectCamera();
            MessageBox.Show(ex.Message, "카메라 연결 실패", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void DisconnectCamera()
    {
        StopAuto();
        IsLive = false;
        _camera.FrameArrived -= OnCameraFrame;
        _camera.ConnectionLost -= OnCameraLost;
        _camera.PreviewWanted = null;
        try { _camera.Close(); } catch (Exception) { }
        CameraConnected = false;
        CameraName = "연결 안 됨";
    }

    private void OnCameraLost() => _ui.BeginInvoke(() =>
    {
        if (!CameraConnected) return;
        DisconnectCamera();
        _main.Status = "카메라 연결이 끊겼습니다. 케이블을 확인한 뒤 다시 연결하세요.";
    });

    partial void OnIsLiveChanged(bool value)
    {
        _live = value;
        if (!value) return;
        if (!CameraConnected) { IsLive = false; return; }
        SelectedFrame = null;   // 저장된 이미지 대신 카메라 영상을 보여 준다(검출 박스도 지워진다)
    }

    /// <summary>미리보기 프레임(촬영 스레드). 화면이 앞 프레임을 그리는 중이면 카메라 쪽에서 이미 걸러진다.</summary>
    private void OnCameraFrame(ImageUtils.RgbBuffer frame)
    {
        if (!_live) return;
        _previewPending = true;
        _ui.BeginInvoke(DispatcherPriority.Background, () =>
        {
            try
            {
                if (!IsLive) return;
                ShowPixels(frame);
            }
            finally { _previewPending = false; }
        });
    }

    /// <summary>프레임을 캔버스에 그린다. 같은 비트맵에 덮어쓰므로 캔버스의 확대·위치가 유지된다.</summary>
    private void ShowPixels(ImageUtils.RgbBuffer frame)
    {
        if (_liveBitmap is null || _liveBitmap.PixelWidth != frame.Width || _liveBitmap.PixelHeight != frame.Height)
            _liveBitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Bgr24, null);
        _liveBitmap.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Data, frame.Stride, 0);
        if (!ReferenceEquals(CurrentBitmap, _liveBitmap)) CurrentBitmap = _liveBitmap;
    }

    private bool CanCapture() => CameraConnected && !IsBusy && !IsAutoMeasuring;

    /// <summary>버튼을 누른 뒤에 찍힌 첫 프레임을 저장하고 목록에 넣어 추론한다.</summary>
    [RelayCommand(CanExecute = nameof(CanCapture))]
    private async Task CaptureAsync()
    {
        try { await CaptureAndMeasureAsync(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "촬영 실패", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    /// <summary>한 장 찍어 저장하고 목록에 넣어 추론한다. 추론까지 끝났으면 true(모델이 없거나 추론에 실패하면 false).</summary>
    private async Task<bool> CaptureAndMeasureAsync()
    {
        var path = await CaptureToFileAsync();
        IsLive = false;
        AddSamples([path]);
        var row = Frames.First(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
        SelectedFrame = row;
        if (Detector is null) { _main.Status = $"촬영 저장: {row.File}. 모델을 불러온 뒤 추론하세요."; return false; }
        await RunRowsAsync([row]);
        return row.IsDone;
    }

    // ---------- 자동 측정 ----------

    /// <summary>저장을 기다리는 프레임을 메모리에 몇 장까지 둘지. 디스크가 촬영을 따라가지 못해 이만큼 쌓이면 그 뒤 프레임은 놓친다.</summary>
    public int AutoSaveQueueFrames { get; set; } = 32;
    /// <summary>검출을 기다리는 프레임을 메모리에 몇 장까지 둘지. 넘으면 메모리에서 내리고, 검출할 때 저장된 파일에서 다시 읽는다(놓치지는 않는다).</summary>
    public int AutoDetectQueueFrames { get; set; } = 8;

    private sealed class AutoItem(FrameRow row, ImageUtils.RgbBuffer frame)
    {
        public FrameRow Row { get; } = row;
        public ImageUtils.RgbBuffer? ForSave = frame;      // 저장이 끝나면 비운다
        public ImageUtils.RgbBuffer? ForDetect = frame;    // 검출이 가져가거나, 메모리가 모자라면 비운다
        public TaskCompletionSource Saved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>이 프레임이 들어온 시각(자동 측정 시작부터, ms).</summary>
        public double CapturedMs;

        private readonly byte[] _buffer = frame.Data;
        private int _users = 2;                             // 저장과 검출
        /// <summary>화면에 그리려고 넘긴 프레임은 돌려주지 않는다(그리는 동안 다른 프레임이 덮어쓰면 안 된다).</summary>
        public volatile bool KeepBuffer;
        /// <summary>저장 또는 검출이 이 프레임을 다 썼다. 둘 다 끝나면 버퍼를 돌려줘서 다음 프레임이 다시 쓴다.</summary>
        public void Release() { if (Interlocked.Decrement(ref _users) == 0 && !KeepBuffer) FrameBuffers.Return(_buffer); }
    }

    private bool CanToggleAuto() => CameraConnected;

    /// <summary>자동 측정 시작/중지. 촬영 중에 누르면 촬영을 멈추고, 밀린 검출을 처리하는 중에 누르면 남은 검출을 건너뛴다.</summary>
    [RelayCommand(CanExecute = nameof(CanToggleAuto))]
    private async Task ToggleAutoAsync()
    {
        if (IsAutoMeasuring) { if (IsAutoDraining) _autoSkipCts?.Cancel(); else StopAuto(); return; }
        if (Detector is null) { MessageBox.Show("모델을 먼저 불러오세요. 오른쪽 '검출 설정'의 '모델'에서 고르면 됩니다."); return; }
        if (IsBusy) return;
        await RunAutoAsync();
    }

    private void StopAuto() => _autoCts?.Cancel();

    /// <summary>
    /// 주기마다 찍고 모든 프레임을 센다. 촬영·저장·검출이 서로 기다리지 않는다:
    ///  - 촬영: 카메라가 주기를 직접 맞춰 찍고, 프레임을 메모리에 넣기만 한다.
    ///  - 저장: 원본을 전부 BMP 로 쓴다(뒤에서, 두 줄로).
    ///  - 검출: 메모리의 프레임을 파일을 거치지 않고 순서대로 센다. 촬영보다 느리면 밀린 만큼 뒤따라가고, 촬영이 끝난 뒤 마저 처리한다.
    /// 찍은 프레임은 곧바로 목록에 '대기'로 들어가고 검출이 끝나면 결과가 채워진다.
    /// </summary>
    public async Task RunAutoAsync()
    {
        // 화면 갱신: 앱에서는 화면 스레드로 보내고, 화면이 없는 실행(테스트)에서는 그 자리에서 차례로 한다
        var ctx = SynchronizationContext.Current; var gate = new object();
        void OnUi(Action a) { if (ctx is null) { lock (gate) a(); } else ctx.Post(_ => a(), null); }

        var cts = new CancellationTokenSource(); var skip = new CancellationTokenSource();
        _autoCts = cts; _autoSkipCts = skip;
        AutoCount = 0; AutoDetected = 0; IsAutoDraining = false; IsAutoMeasuring = true; IsBusy = true;
        IsLive = false; SelectedFrame = null;

        var folder = Path.GetFullPath(CaptureFolder); var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var interval = Math.Max(1, AutoIntervalMs); var max = AutoMaxCount;
        var saveQ = Channel.CreateBounded<AutoItem>(new BoundedChannelOptions(Math.Max(1, AutoSaveQueueFrames)) { SingleWriter = true });
        var detectQ = Channel.CreateUnbounded<AutoItem>(new UnboundedChannelOptions { SingleWriter = true, SingleReader = true });
        var clock = Stopwatch.StartNew();
        int captured = 0, lostToDisk = 0, waitingInMemory = 0, detected = 0, reloaded = 0;
        double firstMs = 0, lastMs = 0; Exception? failure = null; FrameRow? lastDone = null;
        var reachedCount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var detectLimit = Math.Max(1, AutoDetectQueueFrames);
        var flow = new FlowEstimator.Tracker();

        // ---- 촬영(카메라 스레드): 넣기만 하고 바로 돌아간다 ----
        void OnFrame(ImageUtils.RgbBuffer frame)
        {
            if (cts.IsCancellationRequested || (max > 0 && captured >= max)) { FrameBuffers.Return(frame.Data); return; }
            var n = captured + 1; var now = clock.Elapsed.TotalMilliseconds;
            var row = new FrameRow(Path.Combine(folder, $"auto_{stamp}_{n:D5}.bmp"));
            var item = new AutoItem(row, frame) { CapturedMs = now };
            if (!saveQ.Writer.TryWrite(item)) { Interlocked.Increment(ref lostToDisk); FrameBuffers.Return(frame.Data); return; }   // 디스크가 못 따라온다
            captured = n; if (n == 1) firstMs = now; lastMs = now;
            Interlocked.Increment(ref waitingInMemory);
            detectQ.Writer.TryWrite(item);
            OnUi(() => { Frames.Add(row); AutoCount = n; });
            if (max > 0 && n >= max) reachedCount.TrySetResult();
        }

        // ---- 저장: 원본 전부 ----
        async Task SaveLoop()
        {
            await foreach (var item in saveQ.Reader.ReadAllAsync())
            {
                try { ImageUtils.SaveBmp(item.ForSave!, item.Row.Path); item.Saved.TrySetResult(); }
                catch (Exception ex) { failure ??= ex; item.Saved.TrySetException(ex); cts.Cancel(); }
                item.ForSave = null;
                // 검출이 많이 밀렸으면 이 프레임은 메모리에서 내린다. 파일이 있으니 검출할 때 다시 읽으면 된다.
                if (Volatile.Read(ref waitingInMemory) > detectLimit && Interlocked.Exchange(ref item.ForDetect, null) != null)
                { Interlocked.Decrement(ref waitingInMemory); item.Release(); }
                item.Release();
            }
        }

        // ---- 검출: 순서대로 전부 ----
        async Task DetectLoop()
        {
            double lastShownMs = -1000;
            await foreach (var item in detectQ.Reader.ReadAllAsync())
            {
                var frame = Interlocked.Exchange(ref item.ForDetect, null);
                var fromMemory = frame != null;
                if (fromMemory) Interlocked.Decrement(ref waitingInMemory);
                var show = false;
                try
                {
                    if (skip.IsCancellationRequested || failure != null) { flow.Break(); continue; }   // 건너뛴 프레임은 목록에 '대기'로 남는다
                    if (frame is null)
                    {
                        await item.Saved.Task;
                        frame = ImageUtils.LoadBgr24(item.Row.Path); reloaded++;
                    }
                    var sw = Stopwatch.StartNew();
                    var ((dets, roi, span), note) = RunPipeline(frame);
                    var ms = sw.Elapsed.TotalMilliseconds;
                    var count = CountingService.Count(dets, Classes, Capture, roi.Width, roi.Height, span);
                    var row = item.Row; var done = ++detected;
                    var shift = flow.Add(dets, item.CapturedMs, roi);   // 앞 프레임에서 세포가 얼마나 흘렀나
                    // 화면은 초당 서너 번만 바꾼다(프레임마다 바꾸면 화면 그리기가 검출보다 느려진다)
                    var now = clock.Elapsed.TotalMilliseconds; show = now - lastShownMs >= 300;
                    if (show) { lastShownMs = now; item.KeepBuffer = true; }
                    var shown = frame;
                    OnUi(() =>
                    {
                        row.Detections = dets; row.SpanPx = span; row.FilterNote = note; row.Ms = ms; row.ShiftFraction = shift; row.Count = count;
                        AutoDetected = done; lastDone = row;
                        if (!show || !IsAutoMeasuring) return;
                        RefreshSummary();
                        if (ctx is null || SelectedFrame != null) return;   // 화면이 없거나, 사용자가 목록에서 다른 이미지를 보고 있으면 그대로 둔다
                        ShowPixels(shown);
                        ShowDetections(dets.ToList()); Result = count; InferenceMs = ms; _lastFilterNote = note; UpdateCalibrationText(span);
                        OnPropertyChanged(nameof(DetectionText));
                    });
                }
                catch (Exception ex) { failure ??= ex; cts.Cancel(); }
                finally
                {
                    // 다 쓴 프레임 버퍼를 돌려준다. 파일에서 다시 읽은 것은 이 검출만 쓰므로 바로, 카메라 프레임은 저장도 끝났을 때.
                    if (fromMemory) item.Release();
                    else if (frame != null && !show) FrameBuffers.Return(frame.Data);
                }
            }
        }

        var actualMs = double.NaN; string? stopReason = null;
        try
        {
            Directory.CreateDirectory(folder);
            var savers = new[] { Task.Run(SaveLoop), Task.Run(SaveLoop) };
            var detector = Task.Run(DetectLoop);
            try
            {
                actualMs = _camera.StartSequence(interval, OnFrame);
                _main.Status = double.IsNaN(actualMs)
                    ? $"자동 측정 중: 주기 {interval:F0} ms (카메라가 주기를 직접 맞추지 못해 들어오는 프레임 중에서 고릅니다)"
                    : actualMs > interval * 1.02
                        ? $"자동 측정 중: 카메라가 낼 수 있는 가장 짧은 주기 {actualMs:F1} ms 로 찍습니다 (입력 {interval:F0} ms)"
                        : $"자동 측정 중: 주기 {actualMs:F1} ms";
                var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using (cts.Token.Register(() => stopped.TrySetResult()))
                    await Task.WhenAny(reachedCount.Task, stopped.Task);
                if (reachedCount.Task.IsCompleted) stopReason = "정한 횟수를 채웠습니다";
            }
            finally
            {
                try { _camera.StopSequence(); } catch (Exception) { }
                cts.Cancel();                      // 이 뒤로 들어오는 프레임은 받지 않는다
                saveQ.Writer.TryComplete(); detectQ.Writer.TryComplete();
            }
            if (captured > detected && failure is null)
            {
                IsAutoDraining = true;
                _main.Status = $"촬영 끝. 밀린 프레임을 마저 검출하는 중입니다 ({captured - detected}장 남음)";
            }
            await Task.WhenAll(savers);
            await detector;
        }
        catch (Exception ex) { failure ??= ex; }
        finally
        {
            if (ReferenceEquals(_autoCts, cts)) { _autoCts = null; _autoSkipCts = null; }
            var lost = lostToDisk + _camera.LostFrames;
            // 화면 스레드로 보낸 갱신이 모두 끝난 뒤에 마무리한다
            var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            OnUi(() => settled.TrySetResult());
            await settled.Task;
            IsAutoDraining = false; IsAutoMeasuring = false; IsBusy = false;
            RefreshSummary();
            ShowFlow(flow.Summarize(), detected);
            if (RecommendedIntervalMs > 0) stopReason = (stopReason is null ? "" : stopReason + ", ") + $"겹치지 않는 주기 약 {RecommendedIntervalMs:F1} ms";
            if (SelectedFrame is null && lastDone != null) SelectedFrame = lastDone;
            var period = captured > 1 ? $", 실제 평균 주기 {(lastMs - firstMs) / (captured - 1):F1} ms" : "";
            var parts = $"자동 측정 끝: 촬영 {captured}장, 검출 {detected}장{period}";
            if (lost > 0) parts += $", 놓친 프레임 {lost}장";
            if (reloaded > 0) parts += $", 파일에서 다시 읽어 검출 {reloaded}장";
            if (captured > detected) parts += $" (검출하지 않은 {captured - detected}장은 목록에 '대기'로 남았습니다)";
            else if (stopReason != null) parts += $" ({stopReason})";
            _main.Status = parts;
            cts.Dispose(); skip.Dispose();
            if (failure != null) MessageBox.Show(failure.Message, "자동 측정 중단", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>한 프레임을 찍어 촬영 폴더에 BMP 로 저장하고 전체 경로를 돌려준다.</summary>
    public async Task<string> CaptureToFileAsync()
    {
        var frame = await _camera.CaptureAsync();
        var folder = CaptureFolder;
        var path = Path.GetFullPath(Path.Combine(folder, $"capture_{DateTime.Now:yyyyMMdd_HHmmss_fff}.bmp"));
        await Task.Run(() => { Directory.CreateDirectory(folder); ImageUtils.SaveBmp(frame, path); });
        return path;
    }

    [RelayCommand]
    private void BrowseCaptureFolder()
    {
        var dlg = new OpenFolderDialog { ClientGuid = DialogIds.Capture, Title = "촬영한 이미지를 저장할 폴더" };
        if (dlg.ShowDialog() == true) CaptureFolder = dlg.FolderName;
    }

    partial void OnExposureUsChanged(double value) { if (!_syncingCamera && CameraConnected) { _camera.ExposureUs = value; SyncCameraValues(); } }
    partial void OnCameraGainChanged(double value) { if (!_syncingCamera && CameraConnected) { _camera.Gain = value; SyncCameraValues(); } }

    /// <summary>카메라가 실제로 받아들인 값을 화면에 되돌려 보여 준다(허용 범위로 잘린 값 등).</summary>
    private void SyncCameraValues()
    {
        _syncingCamera = true;
        try
        {
            var e = _camera.ExposureUs; if (!double.IsNaN(e)) ExposureUs = Math.Round(e, 1);
            var g = _camera.Gain; if (!double.IsNaN(g)) CameraGain = Math.Round(g, 2);
        }
        finally { _syncingCamera = false; }
    }
}
