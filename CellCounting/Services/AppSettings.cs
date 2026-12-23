using System.IO;
using System.Text.Json;

namespace CellCounting.Services;

/// <summary>
/// 측정 화면의 설정. 프로젝트 파일이 아니라 이 PC 의 앱 설정 파일에 저장해서,
/// 프로젝트를 열지 않아도 앱을 다시 켜면 마지막에 쓰던 모델과 값이 그대로 돌아온다.
/// </summary>
public sealed class MeasureSettings
{
    public string DetectorPath { get; set; } = "";
    public string ClassifierPath { get; set; } = "";
    public bool UseClassifier { get; set; }
    public bool PreferGpu { get; set; } = true;
    public float ConfThreshold { get; set; } = 0.25f;
    public float NmsIoU { get; set; } = 0.5f;
    public float NmsContainment { get; set; } = 0.6f;
    public bool SizeFilterEnabled { get; set; } = true;
    public double SizeReferencePx { get; set; }
    public string CaptureFolder { get; set; } = "";
    public double AutoIntervalMs { get; set; } = 1000;
    public int AutoMaxCount { get; set; }
}

public static class AppSettings
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>이 PC 사용자의 앱 설정 파일(%LOCALAPPDATA%\CellCounter\settings.json).</summary>
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CellCounter", "settings.json");

    /// <summary>설정을 읽는다. 파일이 없거나 깨졌으면 null(기본값으로 시작).</summary>
    public static MeasureSettings? Load(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<MeasureSettings>(File.ReadAllText(path)) : null; }
        catch (Exception) { return null; }
    }

    /// <summary>설정을 쓴다. 저장에 실패해도 앱은 계속 돈다(읽기 전용 폴더 등).</summary>
    public static bool Save(MeasureSettings settings, string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(settings, Json));
            return true;
        }
        catch (Exception) { return false; }
    }
}
