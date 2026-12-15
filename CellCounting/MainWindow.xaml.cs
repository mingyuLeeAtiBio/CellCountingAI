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
        DataContext = _vm;
        Loaded += (_, _) => ApplyStartupArgs(Environment.GetCommandLineArgs().Skip(1).ToArray());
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
                _vm.Inference.ImagePath = img;
                _vm.Inference.CurrentBitmap = Services.ImageUtils.LoadBitmap(img);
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

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_vm.ConfirmDiscard()) { e.Cancel = true; return; }
        if (_vm.Training.IsRunning) _vm.Training.StopCommand.Execute(null);
        base.OnClosing(e);
    }
}
