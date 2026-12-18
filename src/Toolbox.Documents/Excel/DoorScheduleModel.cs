using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Toolbox.Documents.Excel;

/// <summary>
/// Everything the Edge "Door Schedule Template" is filled from. The JSON shape is the door-schedule skill's
/// (examples\golden-hotel.json), so a skill JSON file deserializes straight into it.
/// </summary>
public sealed class DoorScheduleData
{
    [JsonPropertyName("project")] public string Project { get; set; } = "";
    /// <summary>"m/d/yyyy".</summary>
    [JsonPropertyName("date")] public string Date { get; set; } = "";
    [JsonPropertyName("doors")] public List<DoorOpening> Doors { get; set; } = [];
    [JsonPropertyName("sets")] public List<HardwareSetBlock> Sets { get; set; } = [];
    /// <summary>Blocks that are shown but not counted in the totals (e.g. general-note work with qty TBD).</summary>
    [JsonPropertyName("extraBlocks")] public List<HardwareSetBlock> ExtraBlocks { get; set; } = [];
    /// <summary>Optional; derived from the door sizes when null or empty.</summary>
    [JsonPropertyName("roughOpenings")] public List<RoughOpening>? RoughOpenings { get; set; }

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new LooseStringConverter() },
    };

    public static DoorScheduleData FromJson(string json) =>
        JsonSerializer.Deserialize<DoorScheduleData>(json, Json) ?? throw new InvalidDataException("Empty door schedule JSON.");

    public string ToJson() => JsonSerializer.Serialize(this, Json);
}

public sealed record DoorOpening
{
    [JsonPropertyName("unit")] public string Unit { get; init; } = "";
    [JsonPropertyName("unitType")] public string UnitType { get; init; } = "";
    [JsonPropertyName("level")] public string Level { get; init; } = "";
    [JsonPropertyName("area")] public string Area { get; init; } = "";
    [JsonPropertyName("door")] public string Door { get; init; } = "";
    [JsonPropertyName("location")] public string Location { get; init; } = "";
    [JsonPropertyName("width")] public string Width { get; init; } = "";
    [JsonPropertyName("height")] public string Height { get; init; } = "";
    [JsonPropertyName("handing")] public string Handing { get; init; } = "";
    [JsonPropertyName("description")] public string Description { get; init; } = "";
    [JsonPropertyName("slabs")] public int Slabs { get; init; } = 1;
    [JsonPropertyName("thickness")] public string Thickness { get; init; } = "";
    [JsonPropertyName("rating")] public string Rating { get; init; } = "";
    /// <summary>Hardware set, e.g. "#1".</summary>
    [JsonPropertyName("hw")] public string Hw { get; init; } = "";
    [JsonPropertyName("frame")] public string Frame { get; init; } = "";
    [JsonPropertyName("notes")] public string Notes { get; init; } = "";
}

public sealed record HardwareSetBlock
{
    /// <summary>"#1" for a numbered set; null for an extra block.</summary>
    [JsonPropertyName("set")] public string? Set { get; init; }
    [JsonPropertyName("title")] public string Title { get; init; } = "";
    [JsonPropertyName("subtitle")] public string Subtitle { get; init; } = "";
    [JsonPropertyName("items")] public List<HardwareItem> Items { get; init; } = [];
}

public sealed record HardwareItem
{
    /// <summary>A number, or text such as "TBD".</summary>
    [JsonPropertyName("qty")] public string Qty { get; init; } = "";
    [JsonPropertyName("desc")] public string Desc { get; init; } = "";
    [JsonPropertyName("catalog")] public string Catalog { get; init; } = "";
    [JsonPropertyName("finish")] public string Finish { get; init; } = "";
    [JsonPropertyName("mfr")] public string Mfr { get; init; } = "";
    [JsonPropertyName("note")] public string Note { get; init; } = "";
}

public sealed record RoughOpening
{
    [JsonPropertyName("desc")] public string Desc { get; init; } = "";
    [JsonPropertyName("width")] public string Width { get; init; } = "";
    [JsonPropertyName("height")] public string Height { get; init; } = "";
    [JsonPropertyName("roWidth")] public string RoWidth { get; init; } = "";
    [JsonPropertyName("roHeight")] public string RoHeight { get; init; } = "";
    [JsonPropertyName("notes")] public string Notes { get; init; } = "";
}

/// <summary>Reads numbers and null as strings (the skill JSON writes qty as 3 or "TBD").</summary>
public sealed class LooseStringConverter : JsonConverter<string>
{
    public override bool HandleNull => true;

    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.String => reader.GetString() ?? "",
        JsonTokenType.Number => reader.TryGetInt64(out var l) ? l.ToString(CultureInfo.InvariantCulture) : reader.GetDouble().ToString(CultureInfo.InvariantCulture),
        JsonTokenType.True => "true",
        JsonTokenType.False => "false",
        JsonTokenType.Null => "",
        _ => throw new JsonException($"Expected a string, got {reader.TokenType}."),
    };

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}

/// <summary>Door-size arithmetic and the derived tables of write-door-schedule.ps1.</summary>
public static partial class DoorScheduleMath
{
    [GeneratedRegex(@"^\s*(\d+)'\s*-?\s*(\d+)?(?:\s+(\d+)/(\d+))?")]
    private static partial Regex FeetInchesRx();

    /// <summary>"3'-0\"" -> 36; "2'-10 1/2\"" -> 34.5; null if it isn't feet-inches.</summary>
    public static double? ToInches(string? s)
    {
        if (s is null) return null;
        var m = FeetInchesRx().Match(s);
        if (!m.Success) return null;
        double i = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 12;
        if (m.Groups[2].Success) i += int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        if (m.Groups[3].Success && double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) is var d and > 0)
            i += double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) / d;
        return i;
    }

    /// <summary>38 -> "3'-2\""; 85.5 -> "7'-1 1/2\"" (sixteenths, reduced).</summary>
    public static string FromInches(double inches)
    {
        var ft = Math.Floor(inches / 12);
        var r = inches - 12 * ft;
        var w = Math.Floor(r);
        var fr = r - w;
        var frs = "";
        if (fr > 0.01)
        {
            int n = (int)Math.Round(fr * 16), d = 16;
            while (n % 2 == 0 && d > 1) { n /= 2; d /= 2; }
            frs = $" {n}/{d}";
        }
        return string.Create(CultureInfo.InvariantCulture, $"{ft}'-{w}{frs}\"");
    }

    public static bool IsWoodFrame(string? frame) => (frame ?? "").TrimStart().StartsWith("WD", StringComparison.OrdinalIgnoreCase);

    /// <summary>First word of the frame text ("WD frame, PT" -> "WD").</summary>
    public static string FrameKind(string? frame) => (frame ?? "").Trim().Split([' ', ','], 2)[0];

    /// <summary>Door types: width + height + hardware set + rating, in order of first appearance.</summary>
    public static IReadOnlyList<DoorOpening> Types(IEnumerable<DoorOpening> doors) =>
        doors.GroupBy(d => (d.Width, d.Height, d.Hw, d.Rating)).Select(g => g.First()).ToList();

    public static bool SameType(DoorOpening a, DoorOpening b) =>
        a.Width == b.Width && a.Height == b.Height && a.Hw == b.Hw && a.Rating == b.Rating;

    /// <summary>Rough openings derived from the door sizes (wood: W + 2" (x slabs), H + 1-1/2"; others per frame mfr).</summary>
    public static List<RoughOpening> DeriveRoughOpenings(IEnumerable<DoorOpening> doors) =>
        doors.GroupBy(d => (d.Width, d.Height, d.Frame)).Select(g =>
        {
            var d = g.First();
            var wood = IsWoodFrame(d.Frame);
            var wd = ToInches(d.Width);
            var ht = ToInches(d.Height);
            return new RoughOpening
            {
                Desc = wood ? $"Wood single ({g.Count()})" : $"{FrameKind(d.Frame)} frame ({g.Count()})",
                Width = d.Width,
                Height = d.Height,
                RoWidth = wood && wd is { } w ? FromInches(w * Math.Max(1, d.Slabs) + 2) : "Per frame mfr",
                RoHeight = wood && ht is { } h ? FromInches(h + 1.5) : "Per frame mfr",
                Notes = wood ? "Single swing: W + 2\", H + 1-1/2\"" : d.Frame,
            };
        }).ToList();

    /// <summary>"#1", "1", "SET 1", "HW-1", "Set #01" -> "#1"; null when it isn't a numbered set.</summary>
    public static string? NormalizeSet(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var m = Regex.Match(raw.Trim(), @"^(?:(?:HARDWARE\s+)?SET|HW|HDW|H)?\s*[-#.:]?\s*#?\s*0*(\d{1,3}[A-Z]?(?:\.\d)?)$", RegexOptions.IgnoreCase);
        return m.Success ? "#" + m.Groups[1].Value.ToUpperInvariant() : null;
    }
}
