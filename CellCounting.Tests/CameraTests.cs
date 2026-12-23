using System.IO;
using CellCounting.Services;
using CellCounting.ViewModels;
using Xunit;

namespace CellCounting.Tests;

/// <summary>측정 화면의 카메라 흐름. 실제 카메라 대신 가짜 카메라를 끼워 확인한다.</summary>
public class CameraTests
{
    private sealed class FakeCamera : ICameraSource
    {
        public ImageUtils.RgbBuffer Frame = Gradient(64, 48);
        public bool IsOpen { get; private set; }
        public string Name => IsOpen ? "Fake (0001)" : "";
        public Func<bool>? PreviewWanted { get; set; }
        public event Action<ImageUtils.RgbBuffer>? FrameArrived;
        public event Action? ConnectionLost;
        public double ExposureUs { get; set; } = 1234.56;
        public double Gain { get; set; } = 3;
        public IReadOnlyList<CameraDevice> Find() => [new CameraDevice("Fake", "0001")];
        public void Open(string? serial = null) => IsOpen = true;
        public void Close() => IsOpen = false;
        public void Dispose() => Close();
        public Task<ImageUtils.RgbBuffer> CaptureAsync(int timeoutMs = 5000) =>
            IsOpen ? Task.FromResult(Frame) : Task.FromException<ImageUtils.RgbBuffer>(new InvalidOperationException("닫힘"));
        public int LostFrames => 0;
        public int Emitted;
        private volatile Action<ImageUtils.RgbBuffer>? _onFrame;
        /// <summary>실제 카메라처럼 자기 스레드에서 주기마다 프레임을 넘긴다(첫 프레임은 바로).</summary>
        public double StartSequence(double intervalMs, Action<ImageUtils.RgbBuffer> onFrame)
        {
            _onFrame = onFrame; Emitted = 0;
            new Thread(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                for (var k = 0; _onFrame is { } f; k++)
                {
                    var wait = k * intervalMs - sw.Elapsed.TotalMilliseconds;
                    if (wait > 0) Thread.Sleep((int)Math.Ceiling(wait));
                    if (_onFrame is null) break;
                    Emitted++; f(new ImageUtils.RgbBuffer { Data = (byte[])Frame.Data.Clone(), Width = Frame.Width, Height = Frame.Height });   // 프레임마다 새 버퍼
                }
            }) { IsBackground = true }.Start();
            return intervalMs;
        }
        public void StopSequence() => _onFrame = null;
        public void Lose() => ConnectionLost?.Invoke();
        public void Push() => FrameArrived?.Invoke(Frame);
    }

    private static ImageUtils.RgbBuffer Gradient(int w, int h)
    {
        var d = new byte[w * h * 3];
        for (var i = 0; i < d.Length; i++) d[i] = (byte)(i * 7 % 251);
        return new ImageUtils.RgbBuffer { Data = d, Width = w, Height = h };
    }

    [Fact]
    public void SaveBmp_RoundTripsPixelsExactly()
    {
        var src = Gradient(37, 21);   // 줄 끝 채움(패딩)이 생기는 폭
        var path = Path.Combine(TestImages.TempDir(), "f.bmp");
        ImageUtils.SaveBmp(src, path);
        var back = ImageUtils.ToBgr24(ImageUtils.LoadBitmap(path));   // Windows 디코더로 읽어도
        Assert.Equal((src.Width, src.Height), (back.Width, back.Height));
        Assert.Equal(src.Data, back.Data);
        var direct = ImageUtils.LoadBgr24(path);                      // 직접 읽어도 같다
        Assert.Equal((src.Width, src.Height), (direct.Width, direct.Height));
        Assert.Equal(src.Data, direct.Data);

        var png = TestImages.WriteSolidPng(Path.Combine(Path.GetDirectoryName(path)!, "p.png"), 9, 5, (10, 20, 30));
        Assert.Equal(ImageUtils.ToBgr24(ImageUtils.LoadBitmap(png)).Data, ImageUtils.LoadBgr24(png).Data);   // BMP 가 아니면 일반 경로
    }

    [Fact]
    public void Connect_StartsLive_AndDisconnectStopsIt()
    {
        var vm = new MainViewModel().Inference; var cam = new FakeCamera();
        vm.UseCamera(cam);
        Assert.False(vm.CaptureCommand.CanExecute(null));

        vm.ToggleCameraCommand.Execute(null);
        Assert.True(vm.CameraConnected); Assert.True(vm.IsLive); Assert.True(cam.IsOpen);
        Assert.Equal("Fake (0001)", vm.CameraName);
        Assert.Equal(1234.6, vm.ExposureUs);            // 카메라 값을 화면에 가져온다
        Assert.Equal("실시간 화면", vm.CurrentName);
        Assert.True(vm.CaptureCommand.CanExecute(null));
        Assert.True(cam.PreviewWanted!());

        vm.ExposureUs = 5000;                            // 화면에서 바꾸면 카메라로 간다
        Assert.Equal(5000, cam.ExposureUs);

        vm.ToggleCameraCommand.Execute(null);
        Assert.False(vm.CameraConnected); Assert.False(vm.IsLive); Assert.False(cam.IsOpen);
        Assert.Null(cam.PreviewWanted);
    }

    [Fact]
    public void Live_CannotBeTurnedOn_WithoutCamera()
    {
        var vm = new MainViewModel().Inference;
        vm.UseCamera(new FakeCamera());
        vm.IsLive = true;
        Assert.False(vm.IsLive);
    }

    [Fact]
    public async Task Capture_SavesFrame_AndSelectingItStopsLive()
    {
        var vm = new MainViewModel().Inference; var cam = new FakeCamera();
        vm.UseCamera(cam);
        vm.CaptureFolder = Path.Combine(TestImages.TempDir(), "촬영", "하위");   // 없는 폴더는 만든다
        vm.ToggleCameraCommand.Execute(null);

        var path = await vm.CaptureToFileAsync();
        Assert.True(File.Exists(path));
        Assert.StartsWith(vm.CaptureFolder, path);
        Assert.Equal(cam.Frame.Data, ImageUtils.ToBgr24(ImageUtils.LoadBitmap(path)).Data);

        Assert.Equal(1, vm.AddSamples([path]));
        vm.SelectedFrame = vm.Frames[0];                 // 저장된 이미지를 고르면 실시간 화면이 멈춘다
        Assert.False(vm.IsLive);
        Assert.Equal(Path.GetFileNameWithoutExtension(path), vm.CurrentName);
        Assert.NotNull(vm.CurrentBitmap);

        vm.IsLive = true;                                // 다시 켜면 고른 이미지가 풀린다
        Assert.Null(vm.SelectedFrame);
    }

    private static InferenceViewModel AutoReady(out FakeCamera cam)
    {
        var dir = TestImages.TempDir();
        var main = new MainViewModel(); main.Project.Preprocess.Enabled = false;
        var vm = main.Inference; cam = new FakeCamera { Frame = Gradient(400, 400) };
        vm.UseCamera(cam);
        vm.CaptureFolder = Path.Combine(dir, "촬영");
        vm.DetectorPath = TinyOnnx.Write(Path.Combine(dir, "m.onnx"), 400, [100, 100, 130, 130, 0.9f, 0], [200, 200, 230, 230, 0.8f, 1]);
        vm.PreferGpu = false; vm.LoadModelsCommand.Execute(null);
        vm.ToggleCameraCommand.Execute(null);
        return vm;
    }

    [Fact]
    public async Task Auto_MeasuresAtInterval_AndStopsAtCount()
    {
        var vm = AutoReady(out _);
        vm.AutoIntervalMs = 300; vm.AutoMaxCount = 3;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await vm.RunAutoAsync();
        sw.Stop();

        Assert.False(vm.IsAutoMeasuring); Assert.False(vm.IsBusy);
        Assert.Equal((3, 3), (vm.AutoCount, vm.AutoDetected));
        Assert.Equal(3, vm.DoneFrames.Count);                      // 찍은 장마다 추론까지 끝난다
        Assert.All(vm.DoneFrames, f => Assert.True(File.Exists(f.Path)));   // 원본은 전부 저장된다
        Assert.All(vm.DoneFrames, f => Assert.Equal(2, f.Detections.Count));
        Assert.Equal(3, vm.DoneFrames.Select(f => f.Path).Distinct().Count());
        Assert.InRange(sw.ElapsedMilliseconds, 550, 5000);         // 3장 사이의 간격 2번(약 600ms)은 기다린다
        Assert.Equal("자동 측정 시작", vm.AutoText);
        Assert.NotNull(vm.SelectedFrame);                          // 끝나면 마지막으로 센 이미지를 보여 준다
    }

    [Fact]
    public async Task Auto_CountsEveryFrame_EvenWhenCaptureIsFasterThanDetection()
    {
        var vm = AutoReady(out var cam);
        vm.AutoIntervalMs = 5; vm.AutoMaxCount = 30;               // 검출보다 훨씬 빠르게 찍는다
        vm.AutoDetectQueueFrames = 2;                              // 메모리에 조금만 두고 나머지는 저장된 파일에서 다시 읽게 한다

        await vm.RunAutoAsync();

        Assert.Equal((30, 30), (vm.AutoCount, vm.AutoDetected));   // 밀려도 하나도 빼지 않고 센다
        Assert.Equal(30, vm.Frames.Count); Assert.Equal(30, vm.DoneFrames.Count);
        Assert.Equal(Enumerable.Range(1, 30).Select(n => $"{n:D5}"), vm.Frames.Select(f => f.Name[^5..]));   // 찍은 순서대로
        Assert.All(vm.Frames, f => Assert.Equal(cam.Frame.Data, ImageUtils.ToBgr24(ImageUtils.LoadBitmap(f.Path)).Data));
        Assert.Equal(60, vm.Aggregate.Total);                      // 장마다 live 1 + dead 1
    }

    [Fact]
    public async Task Auto_StopsWhenToggledOrDisconnected_AndBlocksManualCapture()
    {
        var vm = AutoReady(out _);
        vm.AutoIntervalMs = 200; vm.AutoMaxCount = 0;             // 0 = 멈출 때까지 계속

        var run = vm.RunAutoAsync();
        for (var i = 0; i < 500 && vm.AutoDetected < 2; i++) await Task.Delay(20);
        Assert.True(vm.IsAutoMeasuring);
        Assert.False(vm.CaptureCommand.CanExecute(null));          // 자동 측정 중에는 수동 촬영을 막는다
        Assert.StartsWith("자동 측정 중지", vm.AutoText);

        await vm.ToggleAutoCommand.ExecuteAsync(null);             // 다시 누르면 멈춘다
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.IsAutoMeasuring);
        var n = vm.AutoCount; Assert.True(n >= 2);
        Assert.Equal(n, vm.AutoDetected);                          // 멈춘 뒤에도 이미 찍은 것은 마저 센다
        await Task.Delay(500);
        Assert.Equal(n, vm.Frames.Count);

        run = vm.RunAutoAsync();                                   // 연결을 끊어도 멈춘다
        for (var i = 0; i < 500 && vm.AutoCount < 1; i++) await Task.Delay(20);
        vm.ToggleCameraCommand.Execute(null);
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.IsAutoMeasuring); Assert.False(vm.CameraConnected);
    }

    [Fact]
    public async Task MeasureSettings_AreSavedAsSoonAsTheyChange()
    {
        var dir = TestImages.TempDir(); var file = Path.Combine(dir, "settings.json");
        var first = new MainViewModel().Inference;
        first.SettingsPath = file;
        first.AutoIntervalMs = 37.5; first.AutoMaxCount = 20;      // 저장 버튼도, 정상 종료도 없이

        var again = new MainViewModel().Inference;                 // 앱이 강제로 끝난 뒤 다시 켠다
        again.SettingsPath = file;
        await again.RestoreSettingsAsync();
        Assert.Equal((37.5, 20), (again.AutoIntervalMs, again.AutoMaxCount));
        Assert.Equal(37.5, AppSettings.Load(file)!.AutoIntervalMs); // 되살리는 중에 파일이 다른 값으로 덮이지 않는다
        Assert.Equal(20, AppSettings.Load(file)!.AutoMaxCount);

        again.ApplyRecommendedIntervalCommand.Execute(null);        // 잰 것이 없으면 주기를 건드리지 않는다
        Assert.Equal(37.5, again.AutoIntervalMs);
    }

    [Fact]
    public async Task MeasureSettings_SurviveRestart_AndReloadTheModel()
    {
        var dir = TestImages.TempDir(); var file = Path.Combine(dir, "설정", "settings.json");
        var model = TinyOnnx.Write(Path.Combine(dir, "m.onnx"), 400, [100, 100, 130, 130, 0.9f, 0]);

        var first = new MainViewModel().Inference;
        first.SettingsPath = file;
        first.DetectorPath = model; first.PreferGpu = false; first.ConfThreshold = 0.4f; first.NmsIoU = 0.3f;
        first.SizeFilterEnabled = false; first.AutoIntervalMs = 250; first.AutoMaxCount = 7; first.CaptureFolder = Path.Combine(dir, "촬영");
        first.LoadModelsCommand.Execute(null);                     // 모델을 불러오면 바로 저장된다
        Assert.True(File.Exists(file));
        first.NmsContainment = 0.2f; first.SaveSettings();         // 앱을 닫을 때의 저장

        var again = new MainViewModel().Inference;                 // 앱을 다시 켠다
        again.SettingsPath = file;
        Assert.True(await again.RestoreSettingsAsync());
        Assert.NotNull(again.Detector); Assert.True(again.HasModel); Assert.Equal("m.onnx", again.ModelName);
        Assert.Equal(model, again.DetectorPath); Assert.False(again.PreferGpu);
        Assert.Equal((0.4f, 0.3f, 0.2f), (again.ConfThreshold, again.NmsIoU, again.NmsContainment));
        Assert.False(again.SizeFilterEnabled);
        Assert.Equal((250d, 7), (again.AutoIntervalMs, again.AutoMaxCount));
        Assert.Equal(first.CaptureFolder, again.CaptureFolder);
        Assert.False(again.IsBusy);
    }

    [Fact]
    public async Task MeasureSettings_MissingModelOrBrokenFile_StartsWithoutModel()
    {
        var dir = TestImages.TempDir(); var file = Path.Combine(dir, "settings.json");
        var vm = new MainViewModel().Inference;
        Assert.False(await vm.RestoreSettingsAsync());             // 경로를 주지 않으면 아무것도 하지 않는다
        vm.SaveSettings(); Assert.False(File.Exists(file));

        AppSettings.Save(new MeasureSettings { DetectorPath = Path.Combine(dir, "없는모델.onnx"), ConfThreshold = 0.6f }, file);
        vm.SettingsPath = file;
        Assert.False(await vm.RestoreSettingsAsync());             // 모델 파일이 지워졌다: 값은 되살리고 모델만 비운다
        Assert.Null(vm.Detector); Assert.Equal(0.6f, vm.ConfThreshold); Assert.EndsWith("없는모델.onnx", vm.DetectorPath);

        File.WriteAllText(file, "{ 깨진 파일");
        var fresh = new MainViewModel().Inference; fresh.SettingsPath = file;
        Assert.False(await fresh.RestoreSettingsAsync());
        Assert.Equal(0.25f, fresh.ConfThreshold);
    }
}
