using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace CellCounting.Services;

/// <summary>
/// Python 스크립트를 자식 프로세스로 실행하고 stdout 의 JSON-lines 이벤트를 전달한다.
/// 스크립트는 한 줄에 하나의 JSON 객체({"event": "...", ...})를 출력해야 하며,
/// JSON 이 아닌 줄은 일반 로그로 취급한다.
/// </summary>
public sealed class PythonRunner
{
    private Process? _proc;

    public bool IsRunning => _proc is { HasExited: false };

    public async Task<int> RunAsync(string python, string script, IEnumerable<string> args,
        Action<string> onLog, Action<JsonElement> onEvent, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = python,
            WorkingDirectory = Path.GetDirectoryName(script),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add(script);
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PYTHONUTF8"] = "1";

        _proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            var line = e.Data.Trim();
            if (line.StartsWith('{') && line.EndsWith('}'))
            {
                try { using var doc = JsonDocument.Parse(line); onEvent(doc.RootElement.Clone()); return; }
                catch (JsonException) { /* 일반 로그로 처리 */ }
            }
            onLog(e.Data);
        };
        _proc.ErrorDataReceived += (_, e) => { if (e.Data != null) onLog(e.Data); };

        try { _proc.Start(); }
        catch (Exception ex) { onLog($"[실행 실패] {ex.Message}"); return -1; }
        _proc.BeginOutputReadLine();
        _proc.BeginErrorReadLine();

        using var reg = ct.Register(Stop);
        await _proc.WaitForExitAsync(CancellationToken.None);
        return _proc.ExitCode;
    }

    public void Stop()
    {
        try { if (_proc is { HasExited: false }) _proc.Kill(entireProcessTree: true); }
        catch { /* 이미 종료됨 */ }
    }
}
