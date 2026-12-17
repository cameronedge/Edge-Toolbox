using System.Diagnostics;
using System.Text;
using Toolbox.Core;

namespace Toolbox.Documents.Cad;

/// <summary>
/// Runs AutoCAD Core Console (accoreconsole.exe, full AutoCAD only) with a generated script.
/// Gotchas carried over from the proven PowerShell skills:
/// <list type="bullet">
/// <item>The Core Console won't LOAD .lsp files from untrusted folders, so all LISP goes inline in the .scr.</item>
/// <item>The .scr must be ASCII: non-ASCII text is written as AutoCAD "\U+XXXX" (see <see cref="Lisp.Str"/>).</item>
/// <item>Console output is UTF-16 with stray NULs; it is decoded and cleaned here.</item>
/// </list>
/// Everything (script, log, AutoCAD's .bak/.dwl files) stays in <c>workFolder</c>, never a project folder.
/// </summary>
public sealed class CoreConsoleRunner : ICadRunner
{
    private readonly string? _exe;

    public CoreConsoleRunner(string? accoreconsolePath = null, TimeSpan? timeout = null)
    {
        _exe = accoreconsolePath ?? AutoCadLocator.FindCoreConsole();
        Timeout = timeout ?? TimeSpan.FromMinutes(10);
    }

    public bool IsAvailable => _exe is not null && File.Exists(_exe);
    public string? ExecutablePath => _exe;
    public TimeSpan Timeout { get; set; }

    /// <summary>Path of the last script/log written (for support).</summary>
    public string? LastScriptPath { get; private set; }
    public string? LastLogPath { get; private set; }

    public async Task<CadRunResult> RunScriptAsync(string? dwg, string scriptText, string workFolder, CancellationToken ct = default)
    {
        if (!IsAvailable) throw new InvalidOperationException("Full AutoCAD (Core Console) isn't installed on this PC.");
        if (scriptText.Any(c => c > 126 || (c < 32 && c is not '\r' and not '\n' and not '\t')))
            throw new ArgumentException("The script must be plain ASCII. Escape text with Lisp.Str().", nameof(scriptText));
        if (dwg is not null && !File.Exists(dwg)) throw new FileNotFoundException("Drawing not found.", dwg);

        Directory.CreateDirectory(workFolder);
        var id = $"acc-{DateTime.Now:HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var scr = Path.Combine(workFolder, id + ".scr");
        var logPath = Path.Combine(workFolder, id + ".log");
        // The script lives in the run's work folder (IWorkspace), never a project folder.
        await using (var fs = new FileStream(scr, FileMode.CreateNew, FileAccess.Write))
            await fs.WriteAsync(Encoding.ASCII.GetBytes(scriptText.EndsWith('\n') ? scriptText : scriptText + "\r\n"), ct);
        LastScriptPath = scr;
        LastLogPath = logPath;

        var started = DateTime.Now.AddSeconds(-2);
        var psi = new ProcessStartInfo(_exe!)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            WorkingDirectory = workFolder,
        };
        if (dwg is not null) { psi.ArgumentList.Add("/i"); psi.ArgumentList.Add(dwg); }
        psi.ArgumentList.Add("/s"); psi.ArgumentList.Add(scr);
        psi.ArgumentList.Add("/l"); psi.ArgumentList.Add("en-US");

        using var proc = new Process { StartInfo = psi };
        var sw = Stopwatch.StartNew();
        proc.Start();
        proc.StandardInput.Close(); // a script that stops at a prompt then ends instead of hanging

        using var outBuf = new MemoryStream();
        using var errBuf = new MemoryStream();
        var readOut = proc.StandardOutput.BaseStream.CopyToAsync(outBuf, CancellationToken.None);
        var readErr = proc.StandardError.BaseStream.CopyToAsync(errBuf, CancellationToken.None);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(Timeout);
        var timedOut = false;
        try { await proc.WaitForExitAsync(timeoutCts.Token); }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await proc.WaitForExitAsync(CancellationToken.None);
        }
        await Task.WhenAll(readOut, readErr);
        sw.Stop();

        var log = Decode(outBuf.ToArray()) + Decode(errBuf.ToArray());
        log += $"\r\n[toolbox] exit={(proc.HasExited ? proc.ExitCode : -1)} elapsed={sw.Elapsed.TotalSeconds:0.0}s" +
               (timedOut ? $" TIMEOUT after {Timeout.TotalSeconds:0}s" : "");
        await using (var lf = new FileStream(logPath, FileMode.CreateNew, FileAccess.Write))
            await lf.WriteAsync(Encoding.UTF8.GetBytes(log), CancellationToken.None);
        ct.ThrowIfCancellationRequested();

        var outputs = Directory.EnumerateFiles(workFolder, "*.dwg", SearchOption.AllDirectories)
            .Where(f => File.GetLastWriteTime(f) >= started)
            .ToList();
        return new CadRunResult(!timedOut && proc.ExitCode == 0, log, outputs);
    }

    /// <summary>Core Console output: UTF-16LE (often), with NULs and backspaces sprinkled in.</summary>
    internal static string Decode(byte[] bytes)
    {
        if (bytes.Length == 0) return "";
        var zeros = 0;
        for (var i = 1; i < bytes.Length; i += 2) if (bytes[i] == 0) zeros++;
        var text = zeros > bytes.Length / 4 ? Encoding.Unicode.GetString(bytes) : Encoding.UTF8.GetString(bytes);
        return text.Replace("\0", "").Replace("\b", "");
    }
}
