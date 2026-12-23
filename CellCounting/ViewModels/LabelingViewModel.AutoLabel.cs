using System.ComponentModel;
using System.IO;
using System.Windows;
using CellCounting.Models;
using CellCounting.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace CellCounting.ViewModels;

/// <summary>
/// 자동 라벨(P): 학습된 모델로 박스를 제안한다. 모델과 신뢰도는 라벨링 탭이 따로 갖고 프로젝트에 저장하므로
/// 추론 탭에서 무엇을 불러왔는지와 관계없이 동작한다.
/// </summary>
public sealed partial class LabelingViewModel
{
    /// <summary>프로젝트의 자동 라벨 설정(바인딩용). 프로젝트가 바뀌면 교체된다.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AutoModelName))] private AutoLabelSettings _auto;

    /// <summary>접힌 패널 제목 옆에 보이는 모델 파일 이름.</summary>
    public string AutoModelName => string.IsNullOrWhiteSpace(Auto.DetectorPath) ? "모델 없음" : Path.GetFileName(Auto.DetectorPath);

    private OnnxDetector? _autoDetector;
    private DateTime _autoDetectorStamp;

    private void AttachAuto(AutoLabelSettings s)
    {
        Auto.PropertyChanged -= OnAutoChanged;
        Auto = s;
        Auto.PropertyChanged += OnAutoChanged;
    }

    private void OnAutoChanged(object? sender, PropertyChangedEventArgs e)
    {
        _main.MarkDirty();
        if (e.PropertyName == nameof(AutoLabelSettings.DetectorPath)) OnPropertyChanged(nameof(AutoModelName));
    }

    [RelayCommand]
    private void BrowseAutoModel()
    {
        var dlg = new OpenFileDialog { ClientGuid = DialogIds.Model, Filter = "ONNX 모델|*.onnx", Title = "자동 라벨에 쓸 검출기 ONNX 선택" };
        var dir = File.Exists(Auto.DetectorPath) ? Path.GetDirectoryName(Auto.DetectorPath) : _main.Training.OutputDir;
        if (Directory.Exists(dir)) dlg.InitialDirectory = Path.GetFullPath(dir);
        if (dlg.ShowDialog() == true) Auto.DetectorPath = dlg.FileName;
    }

    /// <summary>모델을 처음 쓸 때 불러오고 재사용한다. 경로가 바뀌거나 다시 학습해 파일이 덮어써지면 새로 불러온다.</summary>
    private OnnxDetector GetAutoDetector(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"모델 파일을 찾을 수 없습니다.\n{path}\n\n오른쪽 패널의 '자동 라벨'에서 모델을 다시 선택하세요.");
        var stamp = File.GetLastWriteTimeUtc(path);
        if (_autoDetector is { } d && d.ModelPath == path && _autoDetectorStamp == stamp) return d;
        _autoDetector?.Dispose(); _autoDetector = null;
        _autoDetector = new OnnxDetector(path);
        _autoDetectorStamp = stamp;
        return _autoDetector;
    }

    private bool CanAutoLabel() => CurrentImage != null && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanAutoLabel))]
    private async Task AutoLabelAsync()
    {
        if (CurrentImage is null || _raw is null) return;
        if (string.IsNullOrWhiteSpace(Auto.DetectorPath)) BrowseAutoModel();   // 처음 쓸 때 바로 고르게 한다
        if (string.IsNullOrWhiteSpace(Auto.DetectorPath)) return;
        IsBusy = true;
        try
        {
            var img = CurrentImage; var raw = _raw; var path = Auto.DetectorPath;
            var options = new DetectionRunner.Options { ConfThreshold = Auto.ConfThreshold };
            var classes = Classes.ToList(); var pipeline = _main.Preprocess;
            var (key, frames) = SampleFramesOf(img);
            _main.Status = $"자동 라벨 중... ({AutoModelName})";
            var r = await Task.Run(() => DetectionRunner.Run(GetAutoDetector(path), null, pipeline, classes, options,
                ImageUtils.FromBgr24(raw), img.Roi, key, frames));
            if (r.Detections.Count == 0)
            {
                // 모델이 아무것도 못 찾았으면 있던 후보까지 지우지 않는다
                _main.Status = "자동 라벨: 모델이 세포를 찾지 못했습니다. 기존 박스는 그대로 두었습니다. 신뢰도를 낮춰 보세요.";
                return;
            }
            // 후보 박스(C)와 같은 규칙: 이전 점선 제안은 새것으로 바꾸고, 판정한 세포는 건너뛴다
            var judged = img.Boxes.Where(IsLabeled).ToList();
            var fresh = r.Detections.Where(d => !IsAlreadyJudged(d, judged)).ToList();
            var skipped = r.Detections.Count - fresh.Count;
            _bulkEdit = true;
            try
            {
                foreach (var b in img.Boxes.Where(b => b.IsPredicted).ToList()) img.Boxes.Remove(b);
                AddPredicted(img, fresh, asUnlabeled: HideModelSuggestions);
            }
            finally { _bulkEdit = false; }
            RefreshAllThumbnails(); RebuildGallery(); UpdateSummary();
            if (CurrentImage == img) SelectedBox = GalleryItems.FirstOrDefault(b => !IsLabeled(b)) ?? GalleryItems.FirstOrDefault();
            var skipNote = skipped > 0 ? $" 이미 판정한 세포 {skipped}개는 건너뛰었습니다." : "";
            _main.Status = (HideModelSuggestions
                ? $"자동 라벨: {fresh.Count}개 박스를 미확정으로 추가했습니다. 숫자키로 판정하세요."
                : $"자동 라벨: {fresh.Count}개 제안 (점선). 확인 후 '예측 확정'을 누르세요.") + skipNote;
        }
        catch (Exception ex)
        {
            _main.Status = "자동 라벨 실패";
            MessageBox.Show(ex.Message, "자동 라벨 실패", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { IsBusy = false; }
    }
}
