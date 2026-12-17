using System.Text.RegularExpressions;

namespace Toolbox.Tests.Core;

/// <summary>
/// Never-delete guard (docs/01-SPEC.md section 6, review checklist item 2).
/// Scans every src\**\*.cs for calls that delete, overwrite or write files directly, and fails if one is
/// found outside the allow-list. Everything that lands in a project folder must go through
/// <c>ISafeFileWriter</c> (which archives instead of overwriting).
///
/// <para><b>Flagged:</b> File.Delete, Directory.Delete, FileInfo/DirectoryInfo .Delete(), FileSystem.DeleteFile/
/// DeleteDirectory, File.Move/File.Copy/.MoveTo/.CopyTo with overwrite=true, File.WriteAll*, File.AppendAll*,
/// File.AppendText, File.Create, File.CreateText, File.OpenWrite, File.Replace, FileMode.Create / Truncate /
/// Append / OpenOrCreate.</para>
/// <para><b>Not flagged (safe by construction):</b> FileMode.CreateNew and File.Copy/File.Move without overwrite
/// (both fail rather than replace an existing file).</para>
///
/// <para><b>How to allow something:</b> either add the whole file to <see cref="AllowedFiles"/> with the reason
/// (manager approval), or put <c>// safe-write-ok: &lt;reason&gt;</c> on the flagged line, for writes that only ever
/// touch a work folder from IWorkspace or the app's own %LOCALAPPDATA% data. The manager reviews every marker.</para>
/// </summary>
public sealed class NoDeleteGuardTests
{
    public const string LineMarker = "safe-write-ok:";

    /// <summary>Files allowed to use the flagged calls, and why. Paths relative to the repo root.</summary>
    public static readonly IReadOnlyDictionary<string, string> AllowedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["src/Toolbox.Core/SafeFileWriter.cs"] =
            "The archiving writer itself. Its only delete removes its own hidden '.~tbx-<guid>.tmp' staging file after a failed copy.",
        ["src/Toolbox.Core/Workspace.cs"] =
            "Deletes only inside %LOCALAPPDATA%\\EdgeToolbox\\work (run folders, 7-day cleanup); paths outside the root are refused.",
        ["src/Toolbox.Core/Logs.cs"] =
            "Run/admin logs: FileMode.Append to <user>.jsonl only (append-only, never truncated).",
        ["src/Toolbox.Core/JsonSettingsStore.cs"] =
            "The app's own %LOCALAPPDATA%\\EdgeToolbox\\settings.json (write temp + atomic replace).",
    };

    private static readonly (string Name, Regex Pattern)[] Rules =
    [
        ("File.Delete", new(@"\bFile\.Delete\s*\(")),
        ("Directory.Delete", new(@"\bDirectory\.Delete\s*\(")),
        ("FileInfo/DirectoryInfo.Delete()", new(@"\.Delete\s*\(\s*(recursive\s*:\s*)?(true|false)?\s*\)")),
        ("FileSystem.DeleteFile/DeleteDirectory", new(@"\bFileSystem\.Delete(File|Directory)\b")),
        ("File.Move(..., overwrite: true)", new(@"\bFile\.Move\s*\([^;]*?,\s*(overwrite\s*:\s*)?true\s*\)", RegexOptions.Singleline)),
        ("File.Copy(..., true)", new(@"\bFile\.Copy\s*\([^;]*?,\s*(overwrite\s*:\s*)?true\s*\)", RegexOptions.Singleline)),
        ("MoveTo/CopyTo(..., true)", new(@"\.(MoveTo|CopyTo)\s*\([^;]*?,\s*(overwrite\s*:\s*)?true\s*\)", RegexOptions.Singleline)),
        ("File.WriteAll*/AppendAll*/Create/OpenWrite/Replace", new(@"\bFile\.(WriteAll\w*|AppendAll\w*|AppendText|Create|CreateText|OpenWrite|Replace)\s*\(")),
        ("FileMode.Create/Truncate/Append/OpenOrCreate", new(@"\bFileMode\.(Create|Truncate|Append|OpenOrCreate)\b")),
    ];

    public static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Toolbox.slnx"))) return d.FullName;
        throw new InvalidOperationException("Repo root (Toolbox.slnx) not found above " + AppContext.BaseDirectory);
    }

    /// <summary>Violations in one file's text: (line, rule, code).</summary>
    public static IReadOnlyList<(int Line, string Rule, string Code)> Scan(string text)
    {
        var lines = text.Split('\n');
        // Blank out comments (keeping offsets) so documentation can mention File.Delete freely.
        var code = Regex.Replace(text, @"//[^\n]*", m => new string(' ', m.Length));
        code = Regex.Replace(code, @"/\*.*?\*/", m => Regex.Replace(m.Value, @"[^\n]", " "), RegexOptions.Singleline);
        var hits = new List<(int, string, string)>();
        foreach (var (name, rx) in Rules)
        {
            foreach (Match m in rx.Matches(code))
            {
                var line = code.AsSpan(0, m.Index).Count('\n');
                var lastLine = line + m.Value.Count(c => c == '\n');
                var marked = false;
                for (var l = line; l <= lastLine && l < lines.Length; l++)
                    marked |= lines[l].Contains(LineMarker, StringComparison.Ordinal);
                if (!marked) hits.Add((line + 1, name, lines[line].Trim()));
            }
        }
        return hits;
    }

    [Fact]
    public void NoDirectDeletesOrOverwrites_OutsideAllowList()
    {
        var root = RepoRoot();
        var src = Path.Combine(root, "src");
        var files = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(@"\obj\") && !f.Contains(@"\bin\"))
            .ToList();
        Assert.NotEmpty(files);

        var violations = new List<string>();
        foreach (var f in files)
        {
            var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
            if (AllowedFiles.ContainsKey(rel)) continue;
            foreach (var (line, rule, code) in Scan(File.ReadAllText(f)))
                violations.Add($"{rel}:{line}  [{rule}]  {code}");
        }

        Assert.True(violations.Count == 0,
            "Direct delete/overwrite/write calls found. Write project files through ISafeFileWriter, or (work-folder only) " +
            $"add '// {LineMarker} <reason>' for manager review:\n  " + string.Join("\n  ", violations));
    }

    [Fact]
    public void AllowListedFiles_Exist()
    {
        var root = RepoRoot();
        foreach (var rel in AllowedFiles.Keys)
            Assert.True(File.Exists(Path.Combine(root, rel)), $"Allow-listed file is gone; remove it from the list: {rel}");
    }

    [Theory]
    [InlineData("File.Delete(p);")]
    [InlineData("Directory.Delete(p, true);")]
    [InlineData("new FileInfo(p).Delete();")]
    [InlineData("dirInfo.Delete(recursive: true);")]
    [InlineData("File.Move(a, b, overwrite: true);")]
    [InlineData("File.Move(a,\n   b, true);")]
    [InlineData("File.Copy(a, b, true);")]
    [InlineData("fi.CopyTo(b, overwrite: true);")]
    [InlineData("File.WriteAllText(p, s);")]
    [InlineData("await File.WriteAllBytesAsync(p, b);")]
    [InlineData("File.AppendAllLines(p, l);")]
    [InlineData("using var s = File.Create(p);")]
    [InlineData("File.OpenWrite(p);")]
    [InlineData("File.Replace(a, b, c);")]
    [InlineData("new FileStream(p, FileMode.Create);")]
    [InlineData("new FileStream(p, FileMode.Truncate);")]
    [InlineData("new FileStream(p, FileMode.OpenOrCreate);")]
    [InlineData("Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(p);")]
    public void Guard_Catches(string snippet) => Assert.NotEmpty(Scan(snippet));

    [Theory]
    [InlineData("File.Move(a, b);")]
    [InlineData("File.Copy(a, b);")]
    [InlineData("File.Move(a, b, overwrite: false);")]
    [InlineData("new FileStream(p, FileMode.CreateNew, FileAccess.Write);")]
    [InlineData("// File.Delete(p) is never called")]
    [InlineData("/* Directory.Delete(x) */ var a = 1;")]
    [InlineData("File.WriteAllText(p, s); // safe-write-ok: work folder only")]
    [InlineData("writer.CommitAsync(tmp, target);")]
    public void Guard_Allows(string snippet) => Assert.Empty(Scan(snippet));
}
