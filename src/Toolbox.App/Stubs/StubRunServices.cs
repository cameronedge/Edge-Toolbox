using System.Diagnostics;
using System.IO;
using Toolbox.Core;

namespace Toolbox.App.Stubs;

/// <summary>STUB for IRunLog (real one: W2, _Toolbox\runs\&lt;user&gt;.jsonl). Writes to Debug output only.</summary>
public sealed class StubRunLog : IRunLog
{
    public IRunScope Start(string toolId, IProjectContext project) => new Scope(toolId);

    private sealed class Scope(string toolId) : IRunScope
    {
        public string RunId { get; } = $"{DateTime.Now:yyyyMMdd-HHmmss}-{toolId}";
        private void W(string s) => Debug.WriteLine($"[run {RunId}] {s}");
        public void Input(string path) => W($"input {path}");
        public void Output(WriteResult result) => W($"output {result.TargetPath}");
        public void Gate(string gate, string decision) => W($"gate {gate}: {decision}");
        public void Warning(string message) => W($"warning {message}");
        public void Usage(string model, long i, long o, decimal c) => W($"usage {model} {i}/{o} ${c}");
        public void Complete() => W("complete");
        public void Fail(Exception ex) => W($"fail {ex.GetType().Name}");
        public void Dispose() { }
    }
}

/// <summary>STUB for IAdminLog (real one: W2). Debug output only.</summary>
public sealed class StubAdminLog : IAdminLog
{
    public void Record(string action, string? project = null, string? detail = null) =>
        Debug.WriteLine($"[admin] {action} {project} {detail}");
}

/// <summary>STUB for IWorkspace (real one: W2). Scratch folders under %LOCALAPPDATA%\Toolbox\work.</summary>
public sealed class StubWorkspace : IWorkspace
{
    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Toolbox", "work");

    public string NewRunFolder(string toolId)
    {
        var dir = Path.Combine(Root, $"{DateTime.Now:yyyyMMdd-HHmmss}-{toolId}-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string TempFile(string runFolder, string extension) =>
        Path.Combine(runFolder, Guid.NewGuid().ToString("N") + (extension.StartsWith('.') ? extension : "." + extension));
}

/// <summary>
/// STUB for ISafeFileWriter (real one: W2). It refuses every write, so nothing can touch a project
/// folder until the real archive-on-replace writer is wired in.
/// </summary>
public sealed class StubSafeFileWriter : ISafeFileWriter
{
    private static SafeWriteException NotWired() =>
        new("SafeFileWriter is not wired in yet (stub). No project files were written.");
    public Task<WriteResult> CommitAsync(string tempFile, string targetPath, CancellationToken ct = default) => throw NotWired();
    public Task<WriteResult> WriteAllBytesAsync(string targetPath, byte[] data, CancellationToken ct = default) => throw NotWired();
    public void EnsureFolder(string path) => throw NotWired();
}
