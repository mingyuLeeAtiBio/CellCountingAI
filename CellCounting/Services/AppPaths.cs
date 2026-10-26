using System.IO;

namespace CellCounting.Services;

public static class AppPaths
{
    /// <summary>실행 파일 위치에서 상위로 올라가며 ml/ 폴더(학습 스크립트)를 찾는다.</summary>
    public static string FindMlDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var cand = Path.Combine(dir.FullName, "ml");
            if (File.Exists(Path.Combine(cand, "train_detector.py"))) return cand;
            dir = dir.Parent;
        }
        return Path.Combine(AppContext.BaseDirectory, "ml");
    }

    /// <summary>ml/.venv 가 있으면 그 파이썬을, 없으면 PATH 의 python 을 쓴다.</summary>
    public static string DefaultPython()
    {
        var venv = Path.Combine(FindMlDir(), ".venv", "Scripts", "python.exe");
        return File.Exists(venv) ? venv : "python";
    }
}
