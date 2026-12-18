using System.Text;
using System.Text.Json;
using Toolbox.Documents.Excel;

namespace Toolbox.Tools.DoorSchedule;

/// <summary>Keeps the complete rows of a JSON answer that was cut off at max_tokens.</summary>
public static class PartialJson
{
    /// <summary>
    /// The complete objects of the top-level array <paramref name="arrayProperty"/> in a possibly cut-off JSON object,
    /// as raw JSON, in order. Stops at the first object that did not finish. Empty when there is none.
    /// </summary>
    public static IReadOnlyList<string> CompleteItems(string? text, string arrayProperty)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        var bytes = Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(bytes, isFinalBlock: false, state: default);
        int arrayDepth = -1;
        long start = -1;
        try
        {
            while (reader.Read())
            {
                if (arrayDepth < 0)
                {
                    if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 && reader.ValueTextEquals(arrayProperty))
                    {
                        if (!reader.Read()) break;
                        if (reader.TokenType == JsonTokenType.StartArray) arrayDepth = reader.CurrentDepth;
                    }
                    continue;
                }
                if (reader.TokenType == JsonTokenType.EndArray && reader.CurrentDepth == arrayDepth) break;
                if (reader.CurrentDepth != arrayDepth + 1) continue;
                if (reader.TokenType == JsonTokenType.StartObject) start = reader.TokenStartIndex;
                else if (reader.TokenType == JsonTokenType.EndObject && start >= 0)
                {
                    list.Add(Encoding.UTF8.GetString(bytes, (int)start, (int)(reader.BytesConsumed - start)));
                    start = -1;
                }
            }
        }
        catch (JsonException) { /* the cut fell inside a token: keep what finished before it */ }
        return list;
    }

    /// <summary>Deserializes each complete item; an item that doesn't bind is skipped.</summary>
    public static List<T> Items<T>(string? text, string arrayProperty) where T : class
    {
        var list = new List<T>();
        foreach (var raw in CompleteItems(text, arrayProperty))
        {
            try { if (JsonSerializer.Deserialize<T>(raw, DoorPrompts.Json) is { } item) list.Add(item); }
            catch (JsonException) { }
        }
        return list;
    }
}

/// <summary>Collects the parts of one sheet's extraction: de-duplicates by key and says which keys are already read.</summary>
public interface IPartMerger
{
    /// <summary>The rows read so far, in reading order (sent back as "already read").</summary>
    IReadOnlyList<string> Keys { get; }
    /// <summary>Takes a complete answer; returns how many new rows it added and whether the model says more remain.</summary>
    int Accept(string json, out bool more);
    /// <summary>Keeps the complete rows of a cut-off answer; returns how many new rows it added.</summary>
    int Salvage(string? partialJson);
    void Note(string reviewerNote);
}

/// <summary>Merges door schedule parts (v3 answers) of one sheet into one extraction, one row per opening number.</summary>
public sealed class DoorPartMerger(string sheet) : IPartMerger
{
    private readonly List<string> _order = [];
    private readonly Dictionary<string, ExtractedDoor> _best = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DoorTypeRow> _types = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _general = [];
    private readonly List<string> _reviewer = [];

    public IReadOnlyList<string> Keys => _order;

    public int Accept(string json, out bool more)
    {
        var p = DoorPrompts.ParseDoorPage(json);
        more = p.More;
        AddNotes(_general, p.GeneralNotes);
        AddNotes(_reviewer, p.ReviewerNotes);
        return Add(p.DoorTypes ?? [], p.Doors ?? []);
    }

    public int Salvage(string? partialJson) =>
        Add(PartialJson.Items<DoorTypeRow>(partialJson, "door_types"), PartialJson.Items<ExtractedDoorRow>(partialJson, "doors"));

    public void Note(string reviewerNote) => AddNotes(_reviewer, [reviewerNote]);

    private int Add(IReadOnlyList<DoorTypeRow> types, IReadOnlyList<ExtractedDoorRow> doors)
    {
        // this answer's types win for its own rows; a key it didn't repeat falls back to an earlier part's
        var local = new Dictionary<string, DoorTypeRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in types.Where(t => !string.IsNullOrWhiteSpace(t.Key)))
        {
            local[t.Key.Trim()] = t;
            _types.TryAdd(t.Key.Trim(), t);
        }
        int added = 0;
        foreach (var r in doors)
        {
            var tag = (r.Door ?? "").Trim().ToUpperInvariant();
            if (tag.Length == 0) continue;
            var key = (r.Type ?? "").Trim();
            var type = local.GetValueOrDefault(key) ?? _types.GetValueOrDefault(key);
            if (type is null && key.Length > 0) Note($"door {tag}: door type \"{key}\" was not described; check its description and frame");
            var d = new ExtractedDoor(tag, S(r.Unit), S(r.UnitType), S(r.Level), S(r.Area), S(r.Location), S(r.Width), S(r.Height),
                S(r.Thickness), r.Slabs, S(r.Rating), S(type?.Description), S(type?.Frame), S(r.HardwareSet), S(r.Handing),
                S(r.Comments), r.Confidence);
            if (!_best.TryGetValue(tag, out var prev))
            {
                _order.Add(tag);
                _best[tag] = d;
                added++;
            }
            else if (d.Confidence > prev.Confidence) _best[tag] = d; // read twice (a tile overlap, a repeated part): the surer row
        }
        return added;
    }

    public DoorScheduleExtraction ToExtraction() =>
        new(sheet, _order.Select(t => _best[t]).ToList(), _general.ToList(), _reviewer.ToList());

    private static string S(string? s) => s ?? "";

    internal static void AddNotes(List<string> into, IEnumerable<string>? notes)
    {
        foreach (var n in notes ?? [])
            if (!string.IsNullOrWhiteSpace(n) && !into.Contains(n.Trim(), StringComparer.OrdinalIgnoreCase)) into.Add(n.Trim());
    }
}

/// <summary>Merges hardware set parts (v3 answers) of one sheet, one box per set.</summary>
public sealed class SetPartMerger : IPartMerger
{
    private readonly List<string> _labels = [];
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ExtractedSet> _sets = [];
    private readonly List<ExtractedBlock> _blocks = [];
    private readonly List<string> _general = [];
    private readonly List<string> _reviewer = [];

    public IReadOnlyList<string> Keys => _labels;

    public int Accept(string json, out bool more)
    {
        var p = DoorPrompts.ParseSetsPage(json);
        more = p.More;
        DoorPartMerger.AddNotes(_general, p.GeneralNotes);
        DoorPartMerger.AddNotes(_reviewer, p.ReviewerNotes);
        foreach (var b in p.ExtraBlocks ?? [])
            if (!_blocks.Any(x => x.Title.Trim().Equals(b.Title?.Trim(), StringComparison.OrdinalIgnoreCase))) _blocks.Add(b);
        return Add(p.Sets ?? []);
    }

    public int Salvage(string? partialJson) => Add(PartialJson.Items<ExtractedSet>(partialJson, "sets"));

    public void Note(string reviewerNote) => DoorPartMerger.AddNotes(_reviewer, [reviewerNote]);

    private int Add(IEnumerable<ExtractedSet> sets)
    {
        int added = 0;
        foreach (var s in sets)
        {
            var label = (s.Label ?? "").Trim();
            if (label.Length == 0) continue;
            var key = DoorScheduleMath.NormalizeSet(s.Number ?? "") ?? DoorScheduleMath.NormalizeSet(label) ?? label.ToUpperInvariant();
            if (!_seen.Add(key)) continue;
            _labels.Add(label);
            _sets.Add(s with { Items = s.Items ?? [], Subtitle = s.Subtitle ?? "" });
            added++;
        }
        return added;
    }

    public HardwareSetsExtraction ToExtraction() => new(_sets.ToList(), _general.ToList(), _blocks.ToList(), _reviewer.ToList());
}

/// <summary>A door schedule step that could not be read; the message says what to do (no JSON details).</summary>
public sealed class DoorScheduleReadException(string message, Exception? inner = null) : Exception(message, inner);
