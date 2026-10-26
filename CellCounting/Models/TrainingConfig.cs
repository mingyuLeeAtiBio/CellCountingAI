using CommunityToolkit.Mvvm.ComponentModel;

namespace CellCounting.Models;

public sealed partial class TrainingConfig : ObservableObject
{
    /// <summary>ultralytics 가중치 이름 또는 .pt 경로. 상용 배포 시 AGPL 주의.</summary>
    [ObservableProperty] private string _baseModel = "yolo11n.pt";
    [ObservableProperty] private int _epochs = 100;
    [ObservableProperty] private int _imageSize = 640;
    [ObservableProperty] private int _batchSize = 16;
    [ObservableProperty] private double _valFraction = 0.2;
    [ObservableProperty] private string _runName = "cells";
    [ObservableProperty] private int _patchSize = 32;
    [ObservableProperty] private int _classifierEpochs = 50;
}
