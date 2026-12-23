using System.ComponentModel;
using System.Windows;
using CellCounting.ViewModels;

namespace CellCounting;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();

    public MainWindow()
    {
        InitializeComponent();
        // 최대화로 시작한다. 최대화를 풀었을 때의 크기도 작업 영역(작업 표시줄 제외)을 넘지 않게 한다.
        // 1920×1080 에 배율 125% 면 쓸 수 있는 높이가 816 이라 고정 860 은 잘린다.
        var area = SystemParameters.WorkArea;
        Width = Math.Max(MinWidth, Math.Min(Width, area.Width * 0.92));
        Height = Math.Max(MinHeight, Math.Min(Height, area.Height * 0.92));
        // CenterScreen 은 최대화로 시작하면 풀었을 때의 위치에 적용되지 않으므로 직접 가운데에 둔다
        Left = area.Left + Math.Max(0, (area.Width - Width) / 2); Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
        DataContext = _vm;
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.Screen)) SyncNav(); };
        SyncNav();
        Loaded += async (_, _) =>
        {
            var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
            // 지난번 측정 설정과 모델을 되살린다. 시작 인수로 모델을 주면 그쪽이 우선이다.
            _vm.Inference.SettingsPath = Services.AppSettings.DefaultPath;
            if (!args.Contains("--model")) await _vm.Inference.RestoreSettingsAsync();
            ApplyStartupArgs(args);
        };
    }

    /// <summary>
    /// 시작 인수: --model &lt;onnx&gt; [--classifier &lt;onnx&gt;] [--image &lt;png&gt;] [--dir &lt;폴더&gt;] [--project &lt;json&gt;]
    /// 모델을 미리 불러오고 이미지를 주면 추론 탭에서 바로 실행한다. (자동화/데모/검증용)
    /// </summary>
    private async void ApplyStartupArgs(string[] args)
    {
        string? Opt(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        try
        {
            if (Opt("--project") is { } p && System.IO.File.Exists(p)) _vm.OpenProjectFrom(p);
            if (Opt("--model") is { } m)
            {
                _vm.Inference.DetectorPath = m;
                if (Opt("--classifier") is { } c) { _vm.Inference.ClassifierPath = c; _vm.Inference.UseClassifier = true; }
                _vm.Inference.LoadModelsCommand.Execute(null);
                Tabs.SelectedIndex = 2;
            }
            if (Opt("--image") is { } img && System.IO.File.Exists(img))
            {
                _vm.Inference.AddSamples([img]);
                Tabs.SelectedIndex = 2;
                if (_vm.Inference.Detector != null) await _vm.Inference.RunCurrentCommand.ExecuteAsync(null);
            }
            if (Opt("--dir") is { } dir && System.IO.Directory.Exists(dir) && _vm.Inference.Detector != null)
            {
                Tabs.SelectedIndex = 2;
                await _vm.Inference.RunFolderAsync(dir);
            }
        }
        catch (Exception ex) { _vm.Status = $"시작 인수 처리 실패: {ex.Message}"; }
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private void ProjectMenu_Click(object sender, RoutedEventArgs e) => ProjectButton.IsChecked = false;

    private int _lastModelScreen;   // 측정에서 "모델 만들기"로 돌아올 때 마지막으로 보던 화면(라벨링 0, 학습 1)

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        if (ReferenceEquals(sender, ModeMeasure)) _vm.Screen = 2;
        else if (_vm.Screen == 2) _vm.Screen = _lastModelScreen;
    }

    private void Sub_Checked(object sender, RoutedEventArgs e)
    {
        if (IsInitialized) _vm.Screen = ReferenceEquals(sender, SubTrain) ? 1 : 0;
    }

    /// <summary>화면이 바뀌면(버튼, 코드, Ctrl+Tab 어느 쪽이든) 모드 전환·보조 탭·오른쪽 칸을 맞춘다.</summary>
    private void SyncNav()
    {
        var s = _vm.Screen;
        if (s != 2) _lastModelScreen = s;
        ModeMeasure.IsChecked = s == 2; ModeModel.IsChecked = s != 2;
        SubLabel.IsChecked = s == 0; SubTrain.IsChecked = s == 1;
        SubTabs.Visibility = s == 2 ? Visibility.Collapsed : Visibility.Visible;
        RightLabel.Visibility = s == 0 ? Visibility.Visible : Visibility.Collapsed;
        RightTrain.Visibility = s == 1 ? Visibility.Visible : Visibility.Collapsed;
        RightMeasure.Visibility = s == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_vm.ConfirmDiscard()) { e.Cancel = true; return; }
        if (_vm.Training.IsRunning) _vm.Training.StopCommand.Execute(null);
        // 입력 칸에 값을 치고 바로 닫으면 그 값이 아직 반영되지 않았다(칸을 벗어날 때 반영된다). 닫기 전에 반영한다.
        if (System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.TextBox box)
            box.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
        _vm.Inference.ShutdownCamera();
        _vm.Inference.SaveSettings();
        base.OnClosing(e);
    }
}
