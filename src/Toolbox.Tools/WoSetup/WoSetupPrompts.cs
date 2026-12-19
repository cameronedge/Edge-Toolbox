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

/// <summary>Claude's drafting-hour estimate for one WO (Adj Eng Hours), with a one-line basis.</summary>
public sealed record WoEstimate(string Number, double Hours, string Basis);

public sealed record WoEstimateResult(IReadOnlyDictionary<string, WoEstimate> Estimates, IReadOnlyList<string> Notes, int DroppedCells, int Calls);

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


    // ------------------------------------------------------------------ cost estimates (local, for the button tooltips)

    /// <summary>What Suggest would cost now: one call per chunk of the lines that still need a WO, with the real prompt text.</summary>
    public static CostEstimate SuggestCost(PromptRegistry prompts, Func<string, string> modelFor, IReadOnlyList<WoLine> lines,
        IReadOnlyList<WoSpec> existing, IReadOnlyDictionary<int, string> assignments, WoGroupingStyle style)
    {
        var todo = lines.Where(l => l.NeedsAssignment && !(assignments.TryGetValue(l.Row, out var a) && a.Trim().Length > 0)).ToList();
        var def = prompts.Get(PromptId, "1");
        var steps = todo.Chunk(ChunkSize)
            .Select(c => PromptCost.Step(def, modelFor, "Suggest", 1, PromptText(c, existing, style, out _).Length, focus: "grouping the scope lines"))
            .ToList();
        return new CostEstimate(steps.Count == 0 ? [] : [PromptCost.Sum("Suggest", "grouping the scope lines", steps)]);
    }

    /// <summary>What Estimate hours would cost now for <paramref name="wos"/>: one call per batch, with the real prompt text.</summary>
    public static CostEstimate EstimateHoursCost(PromptRegistry prompts, Func<string, string> modelFor, IReadOnlyList<WoLine> lines,
        IReadOnlyList<WoSpec> wos, IReadOnlyDictionary<int, string> assignments)
    {
        var def = prompts.Get(EstimatePromptId, "1");
        var steps = wos.Where(w => w.Number.Trim().Length > 0).Chunk(EstimateBatchSize)
            .Select(b => PromptCost.Step(def, modelFor, "Estimate hours", 1, EstimateText(b, lines, assignments, out _).Length, focus: "estimating drafting hours"))
            .ToList();
        return new CostEstimate(steps.Count == 0 ? [] : [PromptCost.Sum("Estimate hours", "estimating drafting hours", steps)]);
    }

    // ------------------------------------------------------------------ Adj Eng Hours estimate

    public const string EstimatePromptId = "wo-setup.estimate-hours";
    public const int EstimateBatchSize = 20;

    private sealed record EstimateAnswer(
        [property: JsonPropertyName("estimates")] List<EstimateItem>? Estimates,
        [property: JsonPropertyName("notes")] List<string>? Notes);

    private sealed record EstimateItem(
        [property: JsonPropertyName("number")] string? Number,
        [property: JsonPropertyName("hours")] double? Hours,
        [property: JsonPropertyName("basis")] string? Basis);

    private static string MostCommon(IEnumerable<string> values) =>
        values.Where(v => v.Trim().Length > 0).GroupBy(v => v.Trim()).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault() ?? "";

    /// <summary>
    /// The prompt text for a batch of WOs: number, description, type, section and room, then each assigned scope line's
    /// description, scope code, unit, quantity and drawing refs. Nothing else is sent; any cell holding '$' is dropped.
    /// </summary>
    public static string EstimateText(IReadOnlyList<WoSpec> batch, IReadOnlyList<WoLine> lines, IReadOnlyDictionary<int, string> assignments, out int dropped)
    {
        dropped = 0;
        var byWo = lines.Where(l => l.NeedsAssignment && assignments.TryGetValue(l.Row, out var a) && !WoSetupRules.IsNa(a))
            .GroupBy(l => assignments[l.Row].Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        foreach (var w in batch)
        {
            var ls = byWo.GetValueOrDefault(w.Number.Trim()) ?? [];
            sb.Append("WO ").Append(w.Number.Trim()).Append(" | ").Append(Cell(w.Description, ref dropped)).Append(" | ").Append(w.Type.Trim())
              .Append(" | section: ").Append(Cell(MostCommon(ls.Select(l => l.Section)), ref dropped))
              .Append(" | room: ").Append(Cell(MostCommon(ls.Select(l => l.Region.Length > 0 ? l.Region : l.Area)), ref dropped));
            if (w.FloorPlan || WoSetupRules.Parse(w.Number)?.Prefix == "F")
            {
                var level = System.Text.RegularExpressions.Regex.Match(w.Description, @"\d+").Value;
                sb.Append(" | floor plan: level ").Append(level.Length > 0 ? level : "?");
            }
            sb.Append('\n');
            foreach (var l in ls)
            {
                var refs = string.Join(" ", new[] { Cell(l.FloorPlan, ref dropped), Cell(l.Elevation, ref dropped) }.Where(x => x.Length > 0));
                sb.Append("  ").Append(Cell(l.Description, ref dropped)).Append(" | ").Append(Cell(l.ScopeCode, ref dropped))
                  .Append(" | ").Append(Cell(l.Uom, ref dropped)).Append(" | ").Append(Cell(l.Quantity, ref dropped))
                  .Append(" | ").Append(refs).Append('\n');
            }
            if (ls.Count == 0 && !w.FloorPlan) sb.Append("  (no scope lines)\n");
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Asks Claude for drafting-hour estimates of <paramref name="wos"/>, in batches of <see cref="EstimateBatchSize"/>.</summary>
    public static async Task<WoEstimateResult> EstimateAsync(IClaudeClient claude, PromptRegistry prompts, IRunScope log,
        IReadOnlyList<WoLine> lines, IReadOnlyList<WoSpec> wos, IReadOnlyDictionary<int, string> assignments,
        IStepProgress? progress = null, CancellationToken ct = default)
    {
        var def = prompts.Get(EstimatePromptId, "1");
        var estimates = new Dictionary<string, WoEstimate>(StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();
        int dropped = 0, calls = 0;
        var batches = wos.Where(w => w.Number.Trim().Length > 0).Chunk(EstimateBatchSize).ToList();
        for (int i = 0; i < batches.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report("Claude is estimating drafting hours", i, batches.Count);
            var text = EstimateText(batches[i], lines, assignments, out var d);
            dropped += d;
            var res = await claude.AskAsync(def.ToRequest([new TextPart(text)]), ct).ConfigureAwait(false);
            calls++;
            log.Usage(res.Usage.Model, res.Usage.InputTokens, res.Usage.OutputTokens, res.Usage.CostUsd);
            ApplyEstimates(res.Json, batches[i], estimates, notes);
        }
        progress?.Report("Claude is estimating drafting hours", batches.Count, batches.Count);
        if (dropped > 0) log.Warning($"wo-setup: {dropped} cell(s) holding '$' were left out of the hours estimate prompt.");
        return new WoEstimateResult(estimates, notes, dropped, calls);
    }

    /// <summary>Reads one estimate answer: only WOs of the batch, finite non-negative hours rounded to a half hour.</summary>
    internal static void ApplyEstimates(string json, IReadOnlyList<WoSpec> batch, Dictionary<string, WoEstimate> into, List<string> notes)
    {
        EstimateAnswer? ans;
        try { ans = JsonSerializer.Deserialize<EstimateAnswer>(json, Json); }
        catch (JsonException) { notes.Add("An hours estimate answer could not be read and was skipped."); return; }
        if (ans is null) return;
        var numbers = batch.Select(w => w.Number.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var e in ans.Estimates ?? [])
        {
            var no = (e.Number ?? "").Trim();
            if (!numbers.Contains(no)) { if (no.Length > 0) notes.Add($"An estimate for unknown WO \"{no}\" was skipped."); continue; }
            if (e.Hours is not { } h || !double.IsFinite(h) || h < 0 || h > 2000) { notes.Add($"The estimate for {no} was not a usable number and was skipped."); continue; }
            var basis = (e.Basis ?? "").Replace("$", "").Replace('\n', ' ').Trim();
            into[no] = new WoEstimate(no.ToUpperInvariant(), Math.Round(h * 2, MidpointRounding.AwayFromZero) / 2, basis);
        }
        foreach (var n in ans.Notes ?? []) if (!string.IsNullOrWhiteSpace(n)) notes.Add(n.Replace("$", "").Trim());
        int missed = numbers.Count(n => !into.ContainsKey(n));
        if (missed > 0) notes.Add($"{missed} WO(s) got no hours estimate; type their hours by hand.");
    }

    /// <summary>
    /// Puts estimates into the WO list: a WO with no hours gets the estimate; a WO that already has hours keeps them
    /// unless <paramref name="overwrite"/>. Returns the new list and how many WOs were filled.
    /// </summary>
    public static (List<WoSpec> Wos, int Filled) Merge(IReadOnlyList<WoSpec> wos, IReadOnlyDictionary<string, WoEstimate> estimates, bool overwrite = false)
    {
        int filled = 0;
        var list = wos.Select(w =>
        {
            if (!estimates.TryGetValue(w.Number.Trim(), out var e) || (w.AdjHours is not null && !overwrite)) return w;
            filled++;
            return w with { AdjHours = e.Hours, AdjBasis = e.Basis };
        }).ToList();
        return (list, filled);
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
