using System.IO;
using System.Windows;
using CellCounting.Models;
using CellCounting.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace CellCounting.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    [ObservableProperty] private LabelProject _project = new();
    [ObservableProperty] private string? _projectPath;
    [ObservableProperty] private string _status = "준비";
    [ObservableProperty] private bool _isDirty;
    /// <summary>보고 있는 화면. 0 = 모델 만들기 › 라벨링, 1 = 모델 만들기 › 학습, 2 = 측정.</summary>
    [ObservableProperty] private int _screen;

    /// <summary>라벨링 표시·내보내기·추론이 공유하는 전처리 파이프라인(프로젝트 설정을 따른다).</summary>
    public PreprocessPipeline Preprocess { get; }

    public LabelingViewModel Labeling { get; }
    public TrainingViewModel Training { get; }
    public InferenceViewModel Inference { get; }

    public string Title => $"CellCounting - {(ProjectPath is null ? "새 프로젝트" : Path.GetFileName(ProjectPath))}{(IsDirty ? " *" : "")}";
    /// <summary>상단 줄에 보이는 이름. 파일 이름이 모두 project.json 이기 쉬워 폴더 이름을 함께 보여 준다.</summary>
    public string ProjectName => (ProjectPath is null ? "새 프로젝트" : $"{Path.GetFileName(Path.GetDirectoryName(ProjectPath))} / {Path.GetFileName(ProjectPath)}") + (IsDirty ? " *" : "");

    public MainViewModel()
    {
        Preprocess = new PreprocessPipeline(Project.Preprocess);
        Labeling = new LabelingViewModel(this);
        Training = new TrainingViewModel(this);
        Inference = new InferenceViewModel(this);
        BoxAnnotation.ClassLines = Project.Classes.ToDictionary(c => c.Id, c => c.Line);
        Labeling.LoadFromProject(Project);
    }

    partial void OnProjectChanged(LabelProject value) { BoxAnnotation.ClassLines = value.Classes.ToDictionary(c => c.Id, c => c.Line); Preprocess.Settings = value.Preprocess; Preprocess.ClearCache(); }
    partial void OnProjectPathChanged(string? value) { OnPropertyChanged(nameof(Title)); OnPropertyChanged(nameof(ProjectName)); }
    partial void OnIsDirtyChanged(bool value) { OnPropertyChanged(nameof(Title)); OnPropertyChanged(nameof(ProjectName)); }

    public void MarkDirty() => IsDirty = true;

    [RelayCommand]
    private void NewProject()
    {
        if (!ConfirmDiscard()) return;
        Project = new LabelProject();
        ProjectPath = null;
        Labeling.LoadFromProject(Project);
        IsDirty = false;
        Status = "새 프로젝트";
    }

    [RelayCommand]
    private void OpenProject()
    {
        if (!ConfirmDiscard()) return;
        var dlg = new OpenFileDialog { ClientGuid = DialogIds.Project, Filter = "CellCounting 프로젝트 (*.json)|*.json", Title = "프로젝트 열기" };
        if (dlg.ShowDialog() != true) return;
        OpenProjectFrom(dlg.FileName);
    }

    public void OpenProjectFrom(string path)
    {
        try
        {
            Project = ProjectStore.Load(path);
            ProjectPath = path;
            Labeling.LoadFromProject(Project);
            IsDirty = false;
            Status = $"프로젝트 열기: {path} ({Project.Images.Count}장)";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "열기 실패", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    [RelayCommand]
    private void SaveProject()
    {
        if (ProjectPath is null) { SaveProjectAs(); return; }
        SaveTo(ProjectPath);
    }

    [RelayCommand]
    private void SaveProjectAs()
    {
        var dlg = new SaveFileDialog { ClientGuid = DialogIds.Project, Filter = "CellCounting 프로젝트 (*.json)|*.json", FileName = "project.json", Title = "프로젝트 저장" };
        if (dlg.ShowDialog() != true) return;
        SaveTo(dlg.FileName);
    }

    private void SaveTo(string path)
    {
        try
        {
            Labeling.FlushToProject(Project);
            ProjectStore.Save(Project, path);
            ProjectPath = path;
            IsDirty = false;
            Status = $"저장됨: {path}";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "저장 실패", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    public bool ConfirmDiscard()
    {
        if (!IsDirty) return true;
        var r = MessageBox.Show("저장하지 않은 변경이 있습니다. 저장할까요?", "CellCounting", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (r == MessageBoxResult.Cancel) return false;
        if (r == MessageBoxResult.Yes) { SaveProject(); return !IsDirty; }
        return true;
    }
}
