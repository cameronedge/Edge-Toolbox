using System.IO;
using System.Text.Json;
using Toolbox.Core;

namespace Toolbox.App.Stubs;

/// <summary>
/// STUB for ISettingsStore (real one: W2 / Toolbox.Core). Persists per-user settings as JSON under
/// %LOCALAPPDATA%\Toolbox\settings.json (never a project folder). Pass a path to use another file (tests).
/// </summary>
public sealed class StubSettingsStore(string? path = null) : ISettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public string FilePath { get; } = path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Toolbox", "settings.json");

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch (Exception) { /* corrupt settings: fall back to defaults */ }
        return new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, Json));
    }
}
