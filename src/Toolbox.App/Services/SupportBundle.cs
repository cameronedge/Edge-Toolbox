using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Toolbox.Core;

namespace Toolbox.App.Services;

/// <summary>
/// Support bundle (.zip): the settings (no key or secrets), the diagnostics results and the app's own logs.
/// No project documents. Built in the work folder, then placed through ISafeFileWriter (an existing file of
/// the same name is archived, never overwritten).
/// </summary>
public static partial class SupportBundle
{
    [GeneratedRegex("(api.?key|secret|token|password|credential)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretName();

    [GeneratedRegex(@"sk-ant-[A-Za-z0-9_\-]+")]
    private static partial Regex KeyShaped();

    /// <summary>Settings JSON with secret-looking properties removed and key-shaped values masked.</summary>
    public static string ScrubSettings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "{}";
        JsonNode? node;
        try { node = JsonNode.Parse(json); } catch (JsonException) { return "\"(settings file unreadable)\""; }
        if (node is JsonObject o)
            foreach (var k in o.Select(p => p.Key).Where(k => SecretName().IsMatch(k)).ToList()) o.Remove(k);
        return KeyShaped().Replace(node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "{}", "[key]");
    }

    public static async Task<WriteResult> CreateAsync(
        string targetPath, string settingsFile, string logsFolder, IReadOnlyList<DiagnosticResult> diagnostics,
        IWorkspace workspace, ISafeFileWriter writer, CancellationToken ct = default)
    {
        var run = workspace.NewRunFolder("support-bundle");
        var temp = workspace.TempFile(run, ".zip");
        using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
        {
            string? settingsText = null;
            try { if (File.Exists(settingsFile)) settingsText = ReadShared(settingsFile); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Add(zip, "settings.json", ScrubSettings(settingsText));

            var sb = new StringBuilder();
            sb.AppendLine($"{Brand.Name} {AppPaths.AppVersion}  {DateTime.Now:yyyy-MM-dd HH:mm}");
            sb.AppendLine($"OS: {Environment.OSVersion}  .NET {Environment.Version}  64-bit: {Environment.Is64BitProcess}");
            sb.AppendLine();
            foreach (var d in diagnostics) sb.AppendLine($"[{(d.Ok ? "PASS" : "FAIL")}] {d.Check}: {KeyShaped().Replace(d.Detail, "[key]")}");
            Add(zip, "diagnostics.txt", sb.ToString());

            if (Directory.Exists(logsFolder))
                foreach (var f in Directory.EnumerateFiles(logsFolder, "*", SearchOption.TopDirectoryOnly))
                {
                    ct.ThrowIfCancellationRequested();
                    try { Add(zip, "logs/" + Path.GetFileName(f), KeyShaped().Replace(ReadShared(f), "[key]")); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
        }
        return await writer.CommitAsync(temp, targetPath, ct);
    }

    private static string ReadShared(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs);
        return sr.ReadToEnd();
    }

    private static void Add(ZipArchive zip, string name, string text)
    {
        var e = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
        w.Write(text);
    }
}
