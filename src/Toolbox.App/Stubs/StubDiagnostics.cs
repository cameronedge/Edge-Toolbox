using System.IO;
using Toolbox.Core;

namespace Toolbox.App.Stubs;

/// <summary>STUB for IDiagnostics (real one: W2). Minimal, read-only checks.</summary>
public sealed class StubDiagnostics : IDiagnostics
{
    // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS (cloud placeholder, e.g. Egnyte/OneDrive online-only).
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    public Task<IReadOnlyList<DiagnosticResult>> RunAsync(IProjectContext? project, CancellationToken ct = default)
    {
        var list = new List<DiagnosticResult>
        {
            new("AutoCAD (full)", IsFullAutoCadAvailable(out var p), p ?? "accoreconsole.exe not found"),
        };
        if (project is not null)
            list.Add(new("Project root", Directory.Exists(project.Root), project.Root));
        return Task.FromResult<IReadOnlyList<DiagnosticResult>>(list);
    }

    public bool IsFullAutoCadAvailable(out string? accoreconsolePath)
    {
        accoreconsolePath = null;
        try
        {
            var autodesk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Autodesk");
            if (!Directory.Exists(autodesk)) return false;
            foreach (var dir in Directory.EnumerateDirectories(autodesk, "AutoCAD*").OrderDescending())
            {
                if (dir.Contains(" LT", StringComparison.OrdinalIgnoreCase)) continue;
                var exe = Path.Combine(dir, "accoreconsole.exe");
                if (File.Exists(exe)) { accoreconsolePath = exe; return true; }
            }
        }
        catch (Exception) { }
        return false;
    }

    public bool IsOnlineOnly(string path)
    {
        try
        {
            var a = File.GetAttributes(path);
            return (a & (FileAttributes.Offline | RecallOnDataAccess)) != 0;
        }
        catch (Exception) { return false; }
    }

    public bool IsLocked(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (IOException) { return true; }
        catch (Exception) { return false; }
    }
}
