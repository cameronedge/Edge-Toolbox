using System.Text.Json;
using System.Text.Json.Nodes;

namespace Toolbox.Core;

/// <summary>
/// Per-user settings in %LOCALAPPDATA%\EdgeToolbox\settings.json (root injectable for tests).
/// Unknown JSON properties are preserved on save, and can be read/written with
/// <see cref="GetExtra"/>/<see cref="SetExtra"/> (used for KeySource until AppSettings has it).
/// A missing or unreadable file gives the defaults.
/// </summary>
public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private readonly object _gate = new();

    public JsonSettingsStore(string? root = null)
    {
        Root = root ?? AppPaths.LocalRoot;
        FilePath = Path.Combine(Root, "settings.json");
    }

    public string Root { get; }
    public string FilePath { get; }

    /// <summary>Set when the last Load found a corrupt file (it was kept as settings.corrupt-*.json).</summary>
    public string? LoadWarning { get; private set; }

    public AppSettings Load()
    {
        lock (_gate)
        {
            var node = ReadNode();
            if (node is null) return new AppSettings();
            try { return node.Deserialize<AppSettings>(Json) ?? new AppSettings(); }
            catch (JsonException e)
            {
                LoadWarning = $"Settings couldn't be read ({e.Message}); defaults are used.";
                return new AppSettings();
            }
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_gate)
        {
            var node = ReadNode() ?? new JsonObject();
            var fresh = JsonSerializer.SerializeToNode(settings, Json)!.AsObject();
            foreach (var (k, v) in fresh.ToList())
            {
                fresh.Remove(k);
                RemoveCaseInsensitive(node, k);
                node[k] = v;
            }
            WriteNode(node);
        }
    }

    public string? GetExtra(string key)
    {
        lock (_gate)
        {
            var node = ReadNode();
            return node is not null && FindCaseInsensitive(node, key) is { } v && v.GetValueKind() == JsonValueKind.String
                ? v.GetValue<string>() : null;
        }
    }

    public void SetExtra(string key, string? value)
    {
        lock (_gate)
        {
            var node = ReadNode() ?? JsonSerializer.SerializeToNode(new AppSettings(), Json)!.AsObject();
            RemoveCaseInsensitive(node, key);
            if (value is not null) node[key] = value;
            WriteNode(node);
        }
    }

    // ---- file I/O (local app data only, never a project folder) ----

    private JsonObject? ReadNode()
    {
        if (!File.Exists(FilePath)) return null;
        try
        {
            return JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject;
        }
        catch (JsonException e)
        {
            // Keep the broken file for support, start from defaults.
            LoadWarning = $"Settings file was corrupt ({e.Message}); defaults are used.";
            try { File.Move(FilePath, Path.Combine(Root, $"settings.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json")); }
            catch (IOException) { }
            return null;
        }
        catch (IOException) { return null; }
    }

    private void WriteNode(JsonObject node)
    {
        Directory.CreateDirectory(Root);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, node.ToJsonString(Json));
        File.Move(tmp, FilePath, overwrite: true); // atomic replace of the app's own settings file
    }

    private static JsonNode? FindCaseInsensitive(JsonObject o, string key) =>
        o.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

    private static void RemoveCaseInsensitive(JsonObject o, string key)
    {
        foreach (var k in o.Select(p => p.Key).Where(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)).ToList())
            o.Remove(k);
    }
}
