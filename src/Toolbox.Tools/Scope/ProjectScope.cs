using System.Text.Json;
using System.Text.Json.Serialization;
using Toolbox.Core;

namespace Toolbox.Tools.Scope;

/// <summary>What a scope item names: a door opening, a hardware set, a material / hardware tag, a room or area, a work order.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ScopeKind>))]
public enum ScopeKind { Door, HardwareSet, Tag, Room, WorkOrder }

/// <summary>Edge's position on an item.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ScopeItemStatus>))]
public enum ScopeItemStatus { InScope, Excluded, VeRemoved, ByOthers }

/// <summary>Where an item came from.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ScopeSource>))]
public enum ScopeSource { Narrative, Takeoff, Schedule, User }

/// <summary>One scope item. <see cref="Key"/> is normalized (upper case, a set without its "#").</summary>
public sealed record ScopeItem(ScopeKind Kind, string Key, ScopeItemStatus Status, ScopeSource Source, string Evidence = "")
{
    public bool InScope => Status == ScopeItemStatus.InScope;
}

/// <summary>A count the narrative gives without listing the items ("(32) doors").</summary>
public sealed record ScopeCount(ScopeKind Kind, int Quantity, string Evidence);

/// <summary>
/// The project's scope for the drawing tools: the doors, hardware sets, tags, rooms and work orders Edge carries, each with
/// its source and status. Built locally from the narrative, the takeoff and the schedule's vector text, confirmed by the
/// user, saved as scope.json in the project's _Toolbox folder and reused by Door Schedule, Finish &amp; Hardware, Shop Review
/// and WO Setup.
/// </summary>
public sealed class ProjectScope
{
    public const int CurrentVersion = 1;

    [JsonPropertyName("version")] public int Version { get; set; } = CurrentVersion;
    [JsonPropertyName("project")] public string Project { get; set; } = "";
    /// <summary>When the user confirmed it; null while it is only a proposal.</summary>
    [JsonPropertyName("confirmed")] public DateTime? Confirmed { get; set; }
    [JsonPropertyName("confirmedBy")] public string? ConfirmedBy { get; set; }
    /// <summary>File names (not paths' contents) of the inputs it was built from.</summary>
    [JsonPropertyName("sources")] public List<string> Sources { get; set; } = [];
    [JsonPropertyName("items")] public List<ScopeItem> Items { get; set; } = [];
    [JsonPropertyName("counts")] public List<ScopeCount> Counts { get; set; } = [];
    /// <summary>When a run last read the takeoff (materials.read-takeoff-scope) into this scope; later runs reuse it.</summary>
    [JsonPropertyName("takeoffRead")] public DateTime? TakeoffRead { get; set; }
    /// <summary>The takeoff's VE substitutions (product swaps), kept so a run that skips the takeoff still has them.</summary>
    [JsonPropertyName("veSubstitutions")] public List<Toolbox.Tools.Materials.VeSubstitution> VeSubstitutions { get; set; } = [];

    /// <summary>The schedules the user confirmed the scope for ("Doors", "Finish"); a run is scoped only for those.</summary>
    [JsonPropertyName("confirmedFor")] public List<string> ConfirmedFor { get; set; } = [];

    [JsonIgnore] public bool IsConfirmed => Confirmed is not null;

    public bool IsConfirmedFor(ScopeDomain domain) => IsConfirmed && ConfirmedFor.Contains(domain.ToString(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Marks the scope confirmed for a schedule now.</summary>
    public void Confirm(ScopeDomain domain, string? by = null)
    {
        Confirmed = DateTime.Now;
        ConfirmedBy = by;
        if (!IsConfirmedFor(domain)) ConfirmedFor.Add(domain.ToString());
    }

    public static string Normalize(ScopeKind kind, string key)
    {
        var k = (key ?? "").Trim().ToUpperInvariant();
        if (kind == ScopeKind.HardwareSet)
        {
            k = k.TrimStart('#').Trim();
            // "01" and "1" are the same set
            if (int.TryParse(k, out var n)) k = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        return k;
    }

    public ScopeItem? Find(ScopeKind kind, string key)
    {
        var k = Normalize(kind, key);
        return Items.FirstOrDefault(i => i.Kind == kind && i.Key == k);
    }

    /// <summary>Adds or replaces the item of the same kind and key. A user's item is never replaced by a non-user one.</summary>
    public ScopeItem Set(ScopeItem item)
    {
        var n = item with { Key = Normalize(item.Kind, item.Key) };
        if (n.Key.Length == 0) return n;
        int i = Items.FindIndex(x => x.Kind == n.Kind && x.Key == n.Key);
        if (i < 0) Items.Add(n);
        else if (Items[i].Source != ScopeSource.User || n.Source == ScopeSource.User) Items[i] = n;
        else return Items[i];
        return n;
    }

    /// <summary>The in-scope keys of a kind (empty when the scope names none).</summary>
    public IReadOnlySet<string> InScope(ScopeKind kind) =>
        Items.Where(i => i.Kind == kind && i.InScope).Select(i => i.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<ScopeItem> Of(ScopeKind kind) => Items.Where(i => i.Kind == kind).OrderBy(i => i.Key, KeyOrder.Instance).ToList();

    public int? CountOf(ScopeKind kind) => Counts.Where(c => c.Kind == kind).Select(c => (int?)c.Quantity).Max();

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this, Json);

    public static ProjectScope FromJson(string json) =>
        JsonSerializer.Deserialize<ProjectScope>(json, Json) ?? throw new InvalidDataException("Empty scope file.");

    public ProjectScope Clone() => FromJson(System.Text.Encoding.UTF8.GetString(ToJson()));
}

/// <summary>Natural order for tags and door numbers: "2" before "10", "200A" before "200B".</summary>
public sealed class KeyOrder : IComparer<string>
{
    public static readonly KeyOrder Instance = new();

    public int Compare(string? a, string? b)
    {
        a ??= ""; b ??= "";
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
            {
                int si = i, sj = j;
                while (i < a.Length && char.IsDigit(a[i])) i++;
                while (j < b.Length && char.IsDigit(b[j])) j++;
                var na = a[si..i].TrimStart('0'); var nb = b[sj..j].TrimStart('0');
                int c = na.Length != nb.Length ? na.Length.CompareTo(nb.Length) : string.CompareOrdinal(na, nb);
                if (c != 0) return c;
            }
            else
            {
                int c = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j]));
                if (c != 0) return c;
                i++; j++;
            }
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }
}

/// <summary>scope.json in the project's _Toolbox folder. Saved only through the safe writer (the old copy is archived).</summary>
public static class ScopeStore
{
    public const string FileName = "scope.json";

    public static string PathFor(IProjectContext project) => System.IO.Path.Combine(project.PathOf(FolderStandard.ToolboxData), FileName);

    /// <summary>The saved scope, or null when there is none or it can't be read.</summary>
    public static ProjectScope? Load(IProjectContext? project)
    {
        if (project is null) return null;
        try
        {
            var p = PathFor(project);
            return File.Exists(p) ? ProjectScope.FromJson(File.ReadAllText(p)) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>The saved scope when it was confirmed for this schedule; null otherwise.</summary>
    public static ProjectScope? LoadConfirmed(IProjectContext? project, ScopeDomain domain) => Load(project) is { } s && s.IsConfirmedFor(domain) ? s : null;

    public static async Task<WriteResult> SaveAsync(IProjectContext project, ISafeFileWriter writer, ProjectScope scope, CancellationToken ct = default)
    {
        var target = PathFor(project);
        writer.EnsureFolder(System.IO.Path.GetDirectoryName(target)!);
        scope.Project = project.Name;
        return await writer.WriteAllBytesAsync(target, scope.ToJson(), ct).ConfigureAwait(false);
    }
}
