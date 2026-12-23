#if PYLON
using Basler.Pylon;
#endif

namespace CellCounting.Services;

/// <summary>
/// Basler 카메라(pylon .NET). 열려 있는 동안 최신 프레임만 남기며 계속 촬영한다.
/// 프레임 변환(Bayer → BGR24)은 미리보기가 원하거나 촬영 요청이 있을 때만 한다.
/// pylon 이 설치되지 않은 PC 에서 빌드하면 PYLON 기호가 없어 카메라를 찾지 못하는 빈 구현이 된다.
/// </summary>
public sealed class BaslerCamera : ICameraSource
{
    public Func<bool>? PreviewWanted { get; set; }
    public event Action<ImageUtils.RgbBuffer>? FrameArrived;
    public event Action? ConnectionLost;

#if PYLON
    private readonly object _lock = new();
    private Camera? _camera;
    private PixelDataConverter? _converter;
    private TaskCompletionSource<ImageUtils.RgbBuffer>? _capture;
    // 주기 촬영
    private volatile Action<ImageUtils.RgbBuffer>? _sequence;
    private bool _sequenceTakesAll;          // 카메라가 주기를 직접 맞춘다 → 들어오는 프레임을 전부 넘긴다
    private double _sequenceIntervalMs, _sequenceNextMs;
    private readonly System.Diagnostics.Stopwatch _sequenceClock = new();
    private bool? _frameRateEnableBefore;
    private double _frameRateBefore = double.NaN;
    private int _lostFrames;
    public int LostFrames => _lostFrames;

    public bool IsOpen => _camera is { IsOpen: true };
    public string Name { get; private set; } = "";

    public IReadOnlyList<CameraDevice> Find()
    {
        try
        {
            return CameraFinder.Enumerate()
                .Select(c => new CameraDevice(c[CameraInfoKey.ModelName] ?? "", c[CameraInfoKey.SerialNumber] ?? "")).ToList();
        }
        catch (Exception) { return []; }   // pylon 런타임이 없거나 드라이버 오류
    }

    public void Open(string? serial = null)
    {
        Close();
        var cam = serial is null ? new Camera() : new Camera(serial);
        try
        {
            cam.CameraOpened += Configuration.AcquireContinuous!;
            cam.ConnectionLost += OnConnectionLost;
            cam.StreamGrabber!.ImageGrabbed += OnImageGrabbed;
            cam.Open();
            Name = $"{cam.CameraInfo![CameraInfoKey.ModelName]} ({cam.CameraInfo[CameraInfoKey.SerialNumber]})";
            _converter = new PixelDataConverter { OutputPixelFormat = PixelType.BGR8packed };
            _camera = cam;
            // 최신 프레임만: 화면이나 추론이 느려도 오래된 프레임이 쌓이지 않는다
            cam.StreamGrabber.Start(GrabStrategy.LatestImages, GrabLoop.ProvidedByStreamGrabber);
        }
        catch { cam.Dispose(); _camera = null; throw; }
    }

    public void Close()
    {
        Camera? cam; PixelDataConverter? conv; TaskCompletionSource<ImageUtils.RgbBuffer>? pending;
        lock (_lock) { cam = _camera; _camera = null; conv = _converter; _converter = null; pending = _capture; _capture = null; }
        pending?.TrySetException(new InvalidOperationException("카메라 연결이 끊겼습니다."));
        _sequence = null;
        if (cam is null) return;
        try { cam.StreamGrabber!.ImageGrabbed -= OnImageGrabbed; cam.ConnectionLost -= OnConnectionLost; } catch (Exception) { }
        try { if (cam.StreamGrabber!.IsGrabbing) cam.StreamGrabber.Stop(); } catch (Exception) { }
        try { cam.Close(); } catch (Exception) { }
        try { cam.Dispose(); } catch (Exception) { }
        conv?.Dispose();
        Name = "";
    }

    public Task<ImageUtils.RgbBuffer> CaptureAsync(int timeoutMs = 5000)
    {
        if (!IsOpen) return Task.FromException<ImageUtils.RgbBuffer>(new InvalidOperationException("카메라가 연결되어 있지 않습니다."));
        var tcs = new TaskCompletionSource<ImageUtils.RgbBuffer>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock) { _capture?.TrySetCanceled(); _capture = tcs; }
        _ = Task.Delay(timeoutMs).ContinueWith(_ =>
        {
            lock (_lock) { if (ReferenceEquals(_capture, tcs)) _capture = null; }
            tcs.TrySetException(new TimeoutException("카메라에서 프레임을 받지 못했습니다. 트리거 설정이나 케이블을 확인하세요."));
        });
        return tcs.Task;
    }

    private void OnImageGrabbed(object? sender, ImageGrabbedEventArgs e)
    {
        try
        {
            var r = e.GrabResult;
            var sequence = _sequence;
            if (sequence != null)
            {
                if (!r.GrabSucceeded) { Interlocked.Increment(ref _lostFrames); return; }
                if (r.SkippedImageCount > 0) Interlocked.Add(ref _lostFrames, (int)r.SkippedImageCount);
                if (!_sequenceTakesAll)
                {
                    // 카메라가 제 속도로 찍는 중: 예정 시각이 된 뒤의 첫 프레임만 고른다(예정 시각은 누적 오차 없이 일정 간격)
                    var now = _sequenceClock.Elapsed.TotalMilliseconds;
                    if (now < _sequenceNextMs) return;
                    _sequenceNextMs += _sequenceIntervalMs;
                    if (_sequenceNextMs < now) _sequenceNextMs = now + _sequenceIntervalMs;
                }
                var seqConv = _converter; if (seqConv is null) return;
                var seqData = FrameBuffers.Rent(r.Width * r.Height * 3);
                seqConv.Convert(seqData, r);
                sequence(new ImageUtils.RgbBuffer { Data = seqData, Width = r.Width, Height = r.Height });
                return;
            }
            if (!r.GrabSucceeded) return;
            TaskCompletionSource<ImageUtils.RgbBuffer>? capture;
            lock (_lock) { capture = _capture; _capture = null; }
            if (capture is null && PreviewWanted?.Invoke() != true) return;

            var conv = _converter;
            if (conv is null) { capture?.TrySetException(new InvalidOperationException("카메라 연결이 끊겼습니다.")); return; }
            var data = new byte[r.Width * r.Height * 3];
            conv.Convert(data, r);
            var frame = new ImageUtils.RgbBuffer { Data = data, Width = r.Width, Height = r.Height };
            capture?.TrySetResult(frame);
            FrameArrived?.Invoke(frame);
        }
        catch (Exception) { /* 프레임 하나를 버리고 다음 프레임을 기다린다 */ }
    }

    private void OnConnectionLost(object? sender, EventArgs e) => ConnectionLost?.Invoke();

    public double StartSequence(double intervalMs, Action<ImageUtils.RgbBuffer> onFrame)
    {
        var cam = _camera;
        if (cam is not { IsOpen: true }) throw new InvalidOperationException("카메라가 연결되어 있지 않습니다.");
        intervalMs = Math.Max(1, intervalMs);
        var grabber = cam.StreamGrabber!;
        if (grabber.IsGrabbing) grabber.Stop();

        // 카메라에 프레임 속도를 직접 걸면 주기가 카메라 내부 시계로 정확히 맞는다
        var actualMs = double.NaN;
        _frameRateEnableBefore = null;
        try
        {
            if (cam.Parameters.Contains(PLCamera.AcquisitionFrameRateEnable) && cam.Parameters[PLCamera.AcquisitionFrameRateEnable].IsWritable)
            {
                _frameRateEnableBefore = cam.Parameters[PLCamera.AcquisitionFrameRateEnable].GetValue();
                _frameRateBefore = ReadFloat(PLCamera.AcquisitionFrameRate, PLCamera.AcquisitionFrameRateAbs);
                cam.Parameters[PLCamera.AcquisitionFrameRateEnable].SetValue(true);
                WriteFloat(1000.0 / intervalMs, PLCamera.AcquisitionFrameRate, PLCamera.AcquisitionFrameRateAbs);
                var fps = ReadFloat(PLCamera.ResultingFrameRate, PLCamera.ResultingFrameRateAbs);
                if (fps > 0) actualMs = 1000.0 / fps;
            }
        }
        catch (Exception) { actualMs = double.NaN; }

        _lostFrames = 0;
        _sequenceTakesAll = !double.IsNaN(actualMs);
        _sequenceIntervalMs = intervalMs; _sequenceNextMs = 0; _sequenceClock.Restart();
        _sequence = onFrame;
        // 한 장도 버리지 않게: 버퍼를 넉넉히 두고 들어온 순서대로 받는다
        cam.Parameters[PLCameraInstance.MaxNumBuffer].TrySetValue(32);
        grabber.Start(GrabStrategy.OneByOne, GrabLoop.ProvidedByStreamGrabber);
        return actualMs;
    }

    public void StopSequence()
    {
        if (_sequence is null) return;
        _sequence = null;
        var cam = _camera;
        if (cam is not { IsOpen: true }) return;
        try
        {
            var grabber = cam.StreamGrabber!;
            if (grabber.IsGrabbing) grabber.Stop();
            // 프레임 속도 설정을 주기 촬영 전으로 되돌린다(값과 사용 여부 둘 다. 값을 두면 미리보기가 그 속도로 느려진다)
            if (_frameRateEnableBefore is { } before)
            {
                WriteFloat(_frameRateBefore, PLCamera.AcquisitionFrameRate, PLCamera.AcquisitionFrameRateAbs);
                cam.Parameters[PLCamera.AcquisitionFrameRateEnable].TrySetValue(before);
            }
            cam.Parameters[PLCameraInstance.MaxNumBuffer].TrySetValue(10);
            grabber.Start(GrabStrategy.LatestImages, GrabLoop.ProvidedByStreamGrabber);
        }
        catch (Exception) { /* 연결이 끊기는 중이면 ConnectionLost 가 처리한다 */ }
    }

    public double ExposureUs
    {
        get => ReadFloat(PLCamera.ExposureTime, PLCamera.ExposureTimeAbs);
        set => WriteFloat(value, PLCamera.ExposureTime, PLCamera.ExposureTimeAbs);
    }

    public double Gain
    {
        get => ReadFloat(PLCamera.Gain, PLCamera.GainAbs);
        set => WriteFloat(value, PLCamera.Gain, PLCamera.GainAbs);
    }

    // 카메라 세대에 따라 이름이 다르다(USB·ace 2 는 ExposureTime/Gain, 구형 GigE 는 ...Abs). 있는 쪽을 쓴다.
    private double ReadFloat(params FloatName[] names)
    {
        var cam = _camera;
        if (cam is not { IsOpen: true }) return double.NaN;
        try
        {
            foreach (var n in names)
                if (cam.Parameters.Contains(n) && cam.Parameters[n].IsReadable) return cam.Parameters[n].GetValue();
        }
        catch (Exception) { }
        return double.NaN;
    }

    private void WriteFloat(double value, params FloatName[] names)
    {
        var cam = _camera;
        if (cam is not { IsOpen: true } || double.IsNaN(value)) return;
        try
        {
            foreach (var n in names)
                if (cam.Parameters.Contains(n) && cam.Parameters[n].IsWritable) { cam.Parameters[n].TrySetValue(value, FloatValueCorrection.ClipToRange); return; }
        }
        catch (Exception) { }
    }
#else
    public bool IsOpen => false;
    public string Name => "";
    public IReadOnlyList<CameraDevice> Find() => [];
    public void Open(string? serial = null) =>
        throw new InvalidOperationException("이 빌드에는 카메라 지원이 들어 있지 않습니다. Basler pylon 을 설치한 PC 에서 다시 빌드하세요.");
    public void Close() { }
    public Task<ImageUtils.RgbBuffer> CaptureAsync(int timeoutMs = 5000) =>
        Task.FromException<ImageUtils.RgbBuffer>(new InvalidOperationException("카메라가 연결되어 있지 않습니다."));
    public double ExposureUs { get => double.NaN; set { } }
    public double Gain { get => double.NaN; set { } }
    public double StartSequence(double intervalMs, Action<ImageUtils.RgbBuffer> onFrame) => throw new InvalidOperationException("카메라가 연결되어 있지 않습니다.");
    public void StopSequence() { }
    public int LostFrames => 0;
    private void Unused() { FrameArrived?.Invoke(null!); ConnectionLost?.Invoke(); }
#endif

    public void Dispose() => Close();
}
