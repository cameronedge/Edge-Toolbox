using System.Text.Json;
using System.Text.Json.Serialization;
using Toolbox.Claude;
using Toolbox.Tools.Prompts;

namespace Toolbox.Tools.DoorSchedule;

public sealed record ExtractedDoor(
    [property: JsonPropertyName("door")] string Door,
    [property: JsonPropertyName("unit")] string Unit,
    [property: JsonPropertyName("unit_type")] string UnitType,
    [property: JsonPropertyName("level")] string Level,
    [property: JsonPropertyName("area")] string Area,
    [property: JsonPropertyName("location")] string Location,
    [property: JsonPropertyName("width")] string Width,
    [property: JsonPropertyName("height")] string Height,
    [property: JsonPropertyName("thickness")] string Thickness,
    [property: JsonPropertyName("slabs")] int Slabs,
    [property: JsonPropertyName("rating")] string Rating,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("frame")] string Frame,
    [property: JsonPropertyName("hardware_set")] string HardwareSet,
    [property: JsonPropertyName("handing")] string Handing,
    [property: JsonPropertyName("comments")] string Comments,
    [property: JsonPropertyName("confidence")] double Confidence);

public sealed record DoorScheduleExtraction(
    [property: JsonPropertyName("sheet")] string? Sheet,
    [property: JsonPropertyName("doors")] IReadOnlyList<ExtractedDoor> Doors,
    [property: JsonPropertyName("general_notes")] IReadOnlyList<string> GeneralNotes,
    [property: JsonPropertyName("reviewer_notes")] IReadOnlyList<string> ReviewerNotes);

public sealed record ExtractedItem(
    [property: JsonPropertyName("qty")] string Qty,
    [property: JsonPropertyName("desc")] string Desc,
    [property: JsonPropertyName("catalog")] string Catalog,
    [property: JsonPropertyName("finish")] string Finish,
    [property: JsonPropertyName("mfr")] string Mfr,
    [property: JsonPropertyName("note")] string Note);

public sealed record ExtractedSet(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("number")] string? Number,
    [property: JsonPropertyName("subtitle")] string Subtitle,
    [property: JsonPropertyName("sheet_tally")] int? SheetTally,
    [property: JsonPropertyName("items")] IReadOnlyList<ExtractedItem> Items);

public sealed record ExtractedBlock(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("subtitle")] string Subtitle,
    [property: JsonPropertyName("items")] IReadOnlyList<ExtractedItem> Items);

public sealed record HardwareSetsExtraction(
    [property: JsonPropertyName("sets")] IReadOnlyList<ExtractedSet> Sets,
    [property: JsonPropertyName("general_notes")] IReadOnlyList<string> GeneralNotes,
    [property: JsonPropertyName("extra_blocks")] IReadOnlyList<ExtractedBlock> ExtraBlocks,
    [property: JsonPropertyName("reviewer_notes")] IReadOnlyList<string> ReviewerNotes);

public sealed record HandingReading(
    [property: JsonPropertyName("door")] string Door,
    [property: JsonPropertyName("handing")] string Handing,
    [property: JsonPropertyName("swing")] string Swing,
    [property: JsonPropertyName("confidence")] double Confidence,
    [property: JsonPropertyName("note")] string Note);

public sealed record HandingResult([property: JsonPropertyName("doors")] IReadOnlyList<HandingReading> Doors);

public sealed record ScopeLine(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("text")] string Text);

public sealed record ScopeMismatch(
    [property: JsonPropertyName("item")] string Item,
    [property: JsonPropertyName("schedule_count")] string ScheduleCount,
    [property: JsonPropertyName("scope_count")] string ScopeCount,
    [property: JsonPropertyName("sheet_tally")] string SheetTally,
    [property: JsonPropertyName("scope_code")] string ScopeCode,
    [property: JsonPropertyName("message")] string Message)
{
    public override string ToString()
    {
        var parts = new List<string>();
        if (ScheduleCount.Length > 0) parts.Add($"schedule {ScheduleCount}");
        if (ScopeCount.Length > 0) parts.Add($"scope{(ScopeCode.Length > 0 ? " " + ScopeCode : "")} {ScopeCount}");
        if (SheetTally.Length > 0) parts.Add($"sheet tally {SheetTally}");
        return $"{Item}: {string.Join(" vs ", parts)}" + (Message.Length > 0 ? $" ({Message})" : "");
    }
}

public sealed record AddedScope(
    [property: JsonPropertyName("set")] string? Set,
    [property: JsonPropertyName("item_desc")] string ItemDesc,
    [property: JsonPropertyName("scope_code")] string ScopeCode);

public sealed record SeparateAssembly(
    [property: JsonPropertyName("door")] string Door,
    [property: JsonPropertyName("reason")] string Reason);

public sealed record ScopeCheck(
    [property: JsonPropertyName("scope_lines")] IReadOnlyList<ScopeLine> ScopeLines,
    [property: JsonPropertyName("mismatches")] IReadOnlyList<ScopeMismatch> Mismatches,
    [property: JsonPropertyName("added_scope")] IReadOnlyList<AddedScope> AddedScope,
    [property: JsonPropertyName("separate_assemblies")] IReadOnlyList<SeparateAssembly> SeparateAssemblies,
    [property: JsonPropertyName("notes")] IReadOnlyList<string> Notes)
{
    public static ScopeCheck Empty { get; } = new([], [], [], [], []);
}

/// <summary>Builds the door schedule Claude steps from the prompt registry and parses their answers.</summary>
public static class DoorPrompts
{
    public const string ExtractDoorsId = "doors.extract-door-schedule";
    public const string ExtractSetsId = "doors.extract-hardware-sets";
    public const string HandingId = "doors.read-handing";
    public const string ScopeId = "doors.cross-check-scope";

    /// <summary>Pinned prompt versions (v2: live Golden Hotel run, see the prompt files' "changes" line).</summary>
    public const string ExtractVersion = "2", HandingVersion = "2", ScopeVersion = "1";

    public static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static ClaudeRequest Tiles(string id, IReadOnlyList<(byte[] Png, string Label)> tiles, string sheetName, string sheetText,
        string ask, PromptRegistry? registry)
    {
        if (tiles.Count == 0) throw new ArgumentException("At least one tile is required.", nameof(tiles));
        // versions pinned: the tool's output is traced to the exact prompt text
        var p = (registry ?? PromptRegistry.Default).Get(id, ExtractVersion);
        var parts = new List<ClaudePart>();
        parts.AddRange(tiles.Select(t => (ClaudePart)new ImagePart(t.Png, t.Label)));
        parts.Add(new TextPart($"These {tiles.Count} tiles cover sheet {sheetName}. {ask}\n\nVECTOR TEXT OF THE SHEET (may be garbled; the images win):\n{sheetText}"));
        return p.ToRequest(parts);
    }

    public static ClaudeRequest ExtractDoorSchedule(IReadOnlyList<(byte[] Png, string Label)> tiles, string sheetName, string sheetText, PromptRegistry? registry = null) =>
        Tiles(ExtractDoorsId, tiles, sheetName, sheetText, "Return every door in the door schedule.", registry);

    public static ClaudeRequest ExtractHardwareSets(IReadOnlyList<(byte[] Png, string Label)> tiles, string sheetName, string sheetText, PromptRegistry? registry = null) =>
        Tiles(ExtractSetsId, tiles, sheetName, sheetText, "Return every hardware set box, the set tallies and the general hardware notes.", registry);

    public static ClaudeRequest ReadHanding(IReadOnlyList<(byte[] Png, string Label)> crops, IReadOnlyList<(string Door, string Location, string SecureSide)> doors,
        PromptRegistry? registry = null)
    {
        var p = (registry ?? PromptRegistry.Default).Get(HandingId, HandingVersion);
        var parts = new List<ClaudePart>();
        parts.AddRange(crops.Select(c => (ClaudePart)new ImagePart(c.Png, c.Label)));
        parts.Add(new TextPart("DOORS (tag | location | stand on):\n" +
                               string.Join("\n", doors.Select(d => $"{d.Door} | {d.Location} | {d.SecureSide}"))));
        return p.ToRequest(parts);
    }

    public static ClaudeRequest CrossCheckScope(IReadOnlyList<(byte[] Png, string Label)> scopeImages, string scopeText, string scheduleSummaryJson,
        PromptRegistry? registry = null)
    {
        var p = (registry ?? PromptRegistry.Default).Get(ScopeId, ScopeVersion);
        var parts = new List<ClaudePart>();
        parts.AddRange(scopeImages.Select(c => (ClaudePart)new ImagePart(c.Png, c.Label)));
        parts.Add(new TextPart("SCOPE (text lines):\n" + (scopeText.Length > 0 ? scopeText : "(none; see the images)") +
                               "\n\nSCHEDULE:\n" + scheduleSummaryJson));
        return p.ToRequest(parts);
    }

    public static DoorScheduleExtraction ParseDoors(string json) =>
        JsonSerializer.Deserialize<DoorScheduleExtraction>(json, Json) ?? throw new InvalidDataException("Empty door schedule extraction.");

    public static HardwareSetsExtraction ParseSets(string json) =>
        JsonSerializer.Deserialize<HardwareSetsExtraction>(json, Json) ?? throw new InvalidDataException("Empty hardware set extraction.");

    public static HandingResult ParseHanding(string json) =>
        JsonSerializer.Deserialize<HandingResult>(json, Json) ?? throw new InvalidDataException("Empty handing result.");

    public static ScopeCheck ParseScope(string json) =>
        JsonSerializer.Deserialize<ScopeCheck>(json, Json) ?? throw new InvalidDataException("Empty scope check.");
}
