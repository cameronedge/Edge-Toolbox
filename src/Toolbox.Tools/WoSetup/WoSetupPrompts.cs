using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Tools.Narrative;
using Toolbox.Tools.Prompts;

namespace Toolbox.Tools.WoSetup;

/// <summary>What Claude proposed: WOs to add or reuse, line assignments, and notes. Nothing is applied until the user accepts it in the gate.</summary>
public sealed record WoSuggestion(
    IReadOnlyList<WoSpec> WorkOrders,
    IReadOnlyDictionary<int, string> Assignments,
    IReadOnlyList<string> Notes,
    int DroppedCells,
    int Calls);

/// <summary>
/// The "Suggest" step (prompt wo-setup.suggest-groups v1). Only headings, descriptions, areas, scope codes, units and
/// drawing refs are sent; no pricing column is ever read, and any cell holding '$' is dropped (and counted). Long
/// narratives go in chunks; WOs from earlier chunks are passed on so later lines can join them.
/// </summary>
public static class WoSetupPrompts
{
    public const string PromptId = "wo-setup.suggest-groups";
    public const int ChunkSize = 120;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private sealed record Answer(
        [property: JsonPropertyName("work_orders")] List<AnswerWo>? WorkOrders,
        [property: JsonPropertyName("na_rows")] List<int>? NaRows,
        [property: JsonPropertyName("notes")] List<string>? Notes);

    private sealed record AnswerWo(
        [property: JsonPropertyName("number")] string? Number,
        [property: JsonPropertyName("description")] string? Description,
        [property: JsonPropertyName("wo_type")] string? WoType,
        [property: JsonPropertyName("rows")] List<int>? Rows);

    private static string Cell(string? s, ref int dropped)
    {
        var t = (s ?? "").Replace('|', '/').Replace('\n', ' ').Replace('\r', ' ').Trim();
        if (t.Contains('$')) { dropped++; return ""; }
        return t;
    }

    /// <summary>The prompt text for one chunk of lines.</summary>
    public static string PromptText(IReadOnlyList<WoLine> chunk, IReadOnlyList<WoSpec> existing, WoGroupingStyle style, out int dropped)
    {
        dropped = 0;
        var sb = new StringBuilder();
        sb.Append("STYLE: ").Append(style == WoGroupingStyle.ByRoom ? "room" : "element").Append("\n\n");
        sb.Append("EXISTING WOS (number | description | type):\n");
        if (existing.Count == 0) sb.Append("none\n");
        foreach (var w in existing)
            sb.Append(w.Number).Append(" | ").Append(Cell(w.Description, ref dropped)).Append(" | ").Append(w.Type).Append(w.FloorPlan ? " | floor plan" : "").Append('\n');
        sb.Append("\nLINES (row | section | description | area | scope code | unit | drawing refs):\n");
        foreach (var l in chunk)
        {
            var section = Cell(l.Region.Length > 0 && l.Region != l.Section ? l.Region + " > " + l.Section : l.Section, ref dropped);
            var refs = string.Join(" ", new[] { Cell(l.FloorPlan, ref dropped), Cell(l.Elevation, ref dropped) }.Where(x => x.Length > 0));
            sb.Append(l.Row).Append(" | ").Append(section).Append(" | ").Append(Cell(l.Description, ref dropped))
              .Append(" | ").Append(Cell(l.Area, ref dropped)).Append(" | ").Append(Cell(l.ScopeCode, ref dropped))
              .Append(" | ").Append(Cell(l.Uom, ref dropped)).Append(" | ").Append(refs).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Asks Claude for a grouping of the lines that have no WO yet.</summary>
    public static async Task<WoSuggestion> SuggestAsync(IClaudeClient claude, PromptRegistry prompts, IRunScope log,
        IReadOnlyList<WoLine> lines, IReadOnlyList<WoSpec> existing, IReadOnlyDictionary<int, string> assignments, WoGroupingStyle style,
        IStepProgress? progress = null, CancellationToken ct = default)
    {
        var todo = lines.Where(l => l.NeedsAssignment && !(assignments.TryGetValue(l.Row, out var a) && a.Trim().Length > 0)).ToList();
        var known = existing.ToList();
        var result = new Dictionary<int, string>();
        var notes = new List<string>();
        int dropped = 0, calls = 0;
        var chunks = todo.Chunk(ChunkSize).ToList();
        var def = prompts.Get(PromptId, "1");
        for (int i = 0; i < chunks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report("Claude is grouping the scope lines", i, chunks.Count);
            var chunk = chunks[i];
            var text = PromptText(chunk, known, style, out var d);
            dropped += d;
            var res = await claude.AskAsync(def.ToRequest([new TextPart(text)]), ct).ConfigureAwait(false);
            calls++;
            log.Usage(res.Usage.Model, res.Usage.InputTokens, res.Usage.OutputTokens, res.Usage.CostUsd);
            Apply(res.Json, chunk, known, result, notes);
        }
        progress?.Report("Claude is grouping the scope lines", chunks.Count, chunks.Count);
        var added = known.Skip(existing.Count).ToList();
        if (dropped > 0) log.Warning($"wo-setup: {dropped} cell(s) holding '$' were left out of the suggestion prompt.");
        return new WoSuggestion(added, result, notes, dropped, calls);
    }

    /// <summary>Applies one answer: unknown rows are ignored, new numbers are checked, an existing number is reused as is.</summary>
    internal static void Apply(string json, IReadOnlyList<WoLine> chunk, List<WoSpec> known, Dictionary<int, string> result, List<string> notes)
    {
        Answer? ans;
        try { ans = JsonSerializer.Deserialize<Answer>(json, Json); }
        catch (JsonException) { notes.Add("A suggestion answer could not be read and was skipped."); return; }
        if (ans is null) return;
        var rows = chunk.Select(l => l.Row).ToHashSet();
        foreach (var w in ans.WorkOrders ?? [])
        {
            var no = (w.Number ?? "").Trim().ToUpperInvariant();
            if (!NarrativeLayout.WoIdRx().IsMatch(no)) { notes.Add($"Suggested WO \"{w.Number}\" is not a WO number and was skipped."); continue; }
            if (WoSetupRules.Parse(no) is { } p) no = WoSetupRules.Format(p.Prefix, p.Seq);
            var have = known.FirstOrDefault(k => k.Number.Equals(no, StringComparison.OrdinalIgnoreCase));
            if (have is null)
            {
                var type = WoTypes.All.FirstOrDefault(t => t.Equals(w.WoType?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? WoTypes.DraftAndProd;
                var desc = (w.Description ?? "").Replace("$", "").Trim();
                known.Add(new WoSpec(no, desc, type));
            }
            foreach (var r in w.Rows ?? [])
                if (rows.Contains(r)) result.TryAdd(r, no);
        }
        foreach (var r in ans.NaRows ?? [])
            if (rows.Contains(r)) result.TryAdd(r, WoSetupRules.NoWo);
        foreach (var n in ans.Notes ?? []) if (!string.IsNullOrWhiteSpace(n)) notes.Add(n.Trim());
        int missed = chunk.Count(l => !result.ContainsKey(l.Row));
        if (missed > 0) notes.Add($"{missed} line(s) were not placed by the suggestion; assign them by hand.");
    }
}
