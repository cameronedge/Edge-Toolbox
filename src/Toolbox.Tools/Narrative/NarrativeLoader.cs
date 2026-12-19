using System.Text;
using System.Text.Json;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Tools.Prompts;

namespace Toolbox.Tools.Narrative;

/// <summary>
/// How every tool reads the narrative: map the columns by their titles (pricing guard first), ask Claude about
/// header titles only when a required column can't be placed, confirm a non-standard map with the user once, save
/// it in the project's _Toolbox folder keyed by a hash of the titles, then read only the mapped columns.
/// The standard layout needs no question.
/// </summary>
public static class NarrativeLoader
{
    public const string MapFileName = "narrative-map.json";
    public const string GateId = "narrative-columns";
    public const string PromptId = "narrative.map-columns";
    public const string RolesTitle = "Narrative columns";
    public const string ExcludedTitle = "Excluded (pricing / not needed)";
    private const int MaxGateRounds = 3;

    private static readonly JsonSerializerOptions JsonOut = new() { WriteIndented = true };

    public static async Task<NarrativeReadResult> LoadAsync(ToolRunContext ctx, IExcelService excel, string path,
        IClaudeClient? claude = null, PromptRegistry? prompts = null, CancellationToken ct = default)
    {
        var reader = new NarrativeReader(excel);
        var (map, ins) = await ResolveMapAsync(ctx, excel, path, claude, prompts, ct).ConfigureAwait(false);
        return Finish(reader, path, map, ins);
    }

    /// <summary>
    /// The confirmed column map (title heuristics, a saved mapping, Claude on titles only, the user's gate), without
    /// reading any scope rows. For tools that read the narrative their own way (WO Setup).
    /// </summary>
    public static async Task<(NarrativeColumnMap Map, NarrativeInspection Inspection)> ResolveMapAsync(ToolRunContext ctx, IExcelService excel,
        string path, IClaudeClient? claude = null, PromptRegistry? prompts = null, CancellationToken ct = default)
    {
        var reader = new NarrativeReader(excel);
        var ins = reader.Inspect(path);
        var map = ins.Map;
        foreach (var w in ins.Warnings) ctx.Log.Warning("narrative: " + w);

        if (map.IsStandard && ins.Undecided.Count == 0)
            return (map, ins);

        // A mapping the user already confirmed for these exact titles.
        var saved = LoadSaved(ctx);
        if (saved.TryGetValue(map.HeaderHash, out var entry))
        {
            var (applied, refused) = NarrativeLayout.Apply(map with { Columns = new Dictionary<NarrativeRole, string>() }, ToChoices(entry.Columns));
            if (refused.Count == 0 && NarrativeLayout.Required.All(r => applied.Col(r) != null))
            {
                ctx.Log.Gate(GateId, "saved mapping used");
                return (applied, ins);
            }
            ctx.Log.Warning("narrative: the saved column mapping no longer fits (" + string.Join("; ", refused) + "); asking again.");
        }

        // Claude sees header titles only, never cell values; its answer still goes through the guard.
        if (ins.Undecided.Count > 0 && claude != null)
            map = await AskClaudeAsync(ctx, claude, prompts ?? PromptRegistry.Default, map, ct).ConfigureAwait(false);

        map = await ConfirmAsync(ctx, map, ct).ConfigureAwait(false);
        await SaveAsync(ctx, path, map, saved, ct).ConfigureAwait(false);
        return (map, ins);
    }

    /// <summary>
    /// The narrative read with no Claude call and no question, for the scope check before a run: the standard layout,
    /// a mapping the user already confirmed for these titles, or a map the titles place completely. Null when the
    /// columns need a question (the run asks it then) or the file can't be read. The pricing guard runs as always, so
    /// pricing columns are never requested.
    /// </summary>
    public static NarrativeReadResult? TryLoadLocal(IExcelService excel, string path, IProjectContext? project)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        var ext = Path.GetExtension(path);
        if (!ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".xlsm", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var reader = new NarrativeReader(excel);
            var ins = reader.Inspect(path);
            var map = ins.Map;
            if (ins.Undecided.Count > 0 && project is not null
                && ReadSaved(Path.Combine(project.PathOf(FolderStandard.ToolboxData), MapFileName)).TryGetValue(map.HeaderHash, out var entry))
            {
                var (applied, refused) = NarrativeLayout.Apply(map with { Columns = new Dictionary<NarrativeRole, string>() }, ToChoices(entry.Columns));
                if (refused.Count == 0) map = applied;
            }
            if (NarrativeLayout.Required.Any(r => map.Col(r) is null)) return null;
            return Finish(reader, path, map, ins);
        }
        catch (Exception e) when (e is NarrativeLayoutException or IOException or InvalidDataException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    private static NarrativeReadResult Finish(NarrativeReader reader, string path, NarrativeColumnMap map, NarrativeInspection ins)
    {
        var res = reader.Read(path, map);
        return res with { Warnings = ins.Warnings.Concat(res.Warnings).ToList() };
    }

    // ------------------------------------------------------------------ gate

    private static async Task<NarrativeColumnMap> ConfirmAsync(ToolRunContext ctx, NarrativeColumnMap map, CancellationToken ct)
    {
        var flags = new Dictionary<int, string>();
        for (int round = 0; round < MaxGateRounds; round++)
        {
            var tables = BuildTables(map, flags);
            var result = await ctx.Host.ReviewAsync(GateId, tables, ct).ConfigureAwait(false);
            if (!result.Approved)
            {
                ctx.Log.Gate(GateId, "declined");
                throw new NarrativeLayoutException("The narrative column mapping was not confirmed, so the narrative was not read.");
            }
            var edited = result.Tables.FirstOrDefault(t => t.Title == RolesTitle) ?? tables[0];
            var choices = new Dictionary<NarrativeRole, string?>();
            foreach (var row in edited.Rows)
                if (NarrativeLayout.TryParseLabel(row.GetValueOrDefault("Role") ?? "", out var role))
                    choices[role] = row.GetValueOrDefault("Column");
            var (applied, refused) = NarrativeLayout.Apply(map, choices);
            var missing = NarrativeLayout.Required.Where(r => applied.Col(r) is null).ToList();
            if (refused.Count == 0 && missing.Count == 0)
            {
                ctx.Log.Gate(GateId, string.Join(", ", applied.Columns.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}")));
                return applied;
            }
            flags = new Dictionary<int, string>();
            var roles = Enum.GetValues<NarrativeRole>().ToList();
            foreach (var msg in refused.Concat(missing.Select(m => $"{NarrativeLayout.Label(m)}: a column is required.")))
            {
                int idx = roles.FindIndex(r => msg.StartsWith(NarrativeLayout.Label(r) + ":", StringComparison.Ordinal));
                if (idx >= 0) flags[idx] = msg;
            }
            map = applied with { Columns = applied.Columns }; // keep accepted choices, show again
        }
        throw new NarrativeLayoutException(
            "The narrative columns could not be confirmed: a work order (Dwg No) and a description column are needed, and pricing columns can't be used.");
    }

    public static List<ReviewTable> BuildTables(NarrativeColumnMap map, Dictionary<int, string>? flags = null)
    {
        var roles = new ReviewTable
        {
            Title = RolesTitle,
            Columns = ["Role", "Column", "Header"],
            ReadOnlyColumns = ["Role", "Header"],
            Rows = Enum.GetValues<NarrativeRole>().Select(r => new Dictionary<string, string>
            {
                ["Role"] = NarrativeLayout.Label(r),
                ["Column"] = map.Col(r) ?? "",
                ["Header"] = map.Col(r) is { } c ? map.Title(c) : (NarrativeLayout.Required.Contains(r) ? "(required - pick a column)" : "(none - left blank)"),
            }).ToList(),
            Flags = flags ?? [],
        };
        int last = map.Columns.Count == 0 ? 3 : map.Columns.Values.Max(NarrativeLayout.ColIndex);
        var notNeeded = map.Titles.Where(kv => kv.Value.Length > 0 && !map.Columns.Values.Contains(kv.Key)
                                               && map.Excluded.All(e => e.Column != kv.Key) && NarrativeLayout.ColIndex(kv.Key) <= last)
                                  .Select(kv => new ExcludedColumn(kv.Key, kv.Value, "not needed", false));
        var excluded = new ReviewTable
        {
            Title = ExcludedTitle,
            Columns = ["Column", "Header", "Reason"],
            ReadOnlyColumns = ["Column", "Header", "Reason"],
            Rows = map.Excluded.Concat(notNeeded).OrderBy(e => NarrativeLayout.ColIndex(e.Column))
                .Select(e => new Dictionary<string, string>
                {
                    ["Column"] = e.Column,
                    ["Header"] = e.Title,
                    ["Reason"] = e.Pricing ? "pricing - " + e.Reason : e.Reason,
                }).ToList(),
        };
        return [roles, excluded];
    }

    // ------------------------------------------------------------------ Claude (titles only)

    private static readonly Dictionary<string, NarrativeRole> PromptRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["work_order"] = NarrativeRole.WorkOrder, ["prod_no"] = NarrativeRole.ProdNo, ["description"] = NarrativeRole.Description,
        ["floor_plan"] = NarrativeRole.FloorPlan, ["elevation"] = NarrativeRole.Elevation, ["furnished"] = NarrativeRole.Furnished,
        ["installed"] = NarrativeRole.Installed, ["area"] = NarrativeRole.Area, ["scope_code"] = NarrativeRole.ScopeCode,
        ["unit_of_measure"] = NarrativeRole.UnitOfMeasure, ["quantity"] = NarrativeRole.Quantity,
    };

    /// <summary>The prompt text: column letters and titles only. Excluded columns are listed by letter and title.</summary>
    public static string PromptText(NarrativeColumnMap map)
    {
        var sb = new StringBuilder("COLUMNS (letter | title):\n");
        foreach (var (c, t) in map.Titles.Where(kv => !map.IsExcludedForPricing(kv.Key)).OrderBy(kv => NarrativeLayout.ColIndex(kv.Key)))
            sb.Append(c).Append(" | ").Append(t).Append('\n');
        sb.Append("\nEXCLUDED AS PRICING (never pick):\n");
        foreach (var e in map.Excluded.Where(e => e.Pricing))
            sb.Append(e.Column).Append(" | ").Append(e.Title).Append('\n');
        sb.Append("\nALREADY MAPPED BY TITLE:\n");
        foreach (var (r, c) in map.Columns) sb.Append(r).Append(" = ").Append(c).Append('\n');
        return sb.ToString();
    }

    private static async Task<NarrativeColumnMap> AskClaudeAsync(ToolRunContext ctx, IClaudeClient claude, PromptRegistry prompts,
        NarrativeColumnMap map, CancellationToken ct)
    {
        ctx.Host.Progress("Asking Claude which narrative columns hold what (header titles only)...");
        ctx.Progress.Working("Claude is reading the narrative column titles");
        try
        {
            var req = prompts.Get(PromptId, "1").ToRequest([new TextPart(PromptText(map))]);
            var res = await claude.AskAsync(req, ct).ConfigureAwait(false);
            ctx.Log.Usage(res.Usage.Model, res.Usage.InputTokens, res.Usage.OutputTokens, res.Usage.CostUsd);
            using var doc = JsonDocument.Parse(res.Json);
            var choices = new Dictionary<NarrativeRole, string?>();
            foreach (var r in doc.RootElement.GetProperty("roles").EnumerateArray())
                if (PromptRoles.TryGetValue(r.GetProperty("role").GetString() ?? "", out var role) && !map.Columns.ContainsKey(role))
                {
                    var col = r.GetProperty("column").GetString() ?? "";
                    if (col.Trim().Length > 0) choices[role] = col;
                }
            var (applied, refused) = NarrativeLayout.Apply(map, choices);
            foreach (var x in refused) ctx.Log.Warning("narrative: Claude's column choice refused: " + x);
            return applied;
        }
        catch (Exception e) when (e is ClaudeException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            ctx.Log.Warning("narrative: Claude could not map the columns (" + e.Message + "); please pick them.");
            return map;
        }
    }

    // ------------------------------------------------------------------ saved mappings

    public sealed record SavedMap(string Narrative, Dictionary<string, string> Columns, DateTime Confirmed);

    public static string MapPath(ToolRunContext ctx) => Path.Combine(ctx.Project.PathOf(FolderStandard.ToolboxData), MapFileName);

    private static Dictionary<string, SavedMap> LoadSaved(ToolRunContext ctx)
    {
        try
        {
            var p = MapPath(ctx);
            if (!File.Exists(p)) return [];
            return JsonSerializer.Deserialize<Dictionary<string, SavedMap>>(File.ReadAllText(p)) ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            ctx.Log.Warning("narrative: the saved column mapping could not be read (" + e.Message + ").");
            return [];
        }
    }

    private static Dictionary<NarrativeRole, string?> ToChoices(Dictionary<string, string> cols)
    {
        var d = new Dictionary<NarrativeRole, string?>();
        foreach (var (k, v) in cols)
            if (Enum.TryParse<NarrativeRole>(k, true, out var r)) d[r] = v;
        return d;
    }

    /// <summary>
    /// The cost of the title-only column mapping fallback for this narrative, or null when it won't be asked (the
    /// standard layout, every column placed by title, or a mapping already saved for these titles). Local only.
    /// </summary>
    public static CostStep? EstimateMapping(IExcelService excel, string path, IProjectContext? project, IClaudeClient? claude,
        PromptRegistry? prompts = null)
    {
        if (claude is null || string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        var ext = Path.GetExtension(path);
        if (!ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".xlsm", StringComparison.OrdinalIgnoreCase)) return null;
        NarrativeInspection ins;
        try { ins = new NarrativeReader(excel).Inspect(path); }
        catch (Exception e) when (e is NarrativeLayoutException or IOException or InvalidDataException or KeyNotFoundException or InvalidOperationException) { return null; }
        if (ins.Map.IsStandard && ins.Undecided.Count == 0 || ins.Undecided.Count == 0) return null;
        if (project is not null)
        {
            var saved = ReadSaved(Path.Combine(project.PathOf(FolderStandard.ToolboxData), MapFileName));
            if (saved.TryGetValue(ins.Map.HeaderHash, out var entry))
            {
                var (applied, refused) = NarrativeLayout.Apply(ins.Map with { Columns = new Dictionary<NarrativeRole, string>() }, ToChoices(entry.Columns));
                if (refused.Count == 0 && NarrativeLayout.Required.All(r => applied.Col(r) != null)) return null;
            }
        }
        return PromptCost.Step((prompts ?? PromptRegistry.Default).Get(PromptId, "1"), ToolCostEstimates.ModelResolver(claude),
            "Narrative column mapping", 1, PromptText(ins.Map).Length, focus: "mapping the narrative columns");
    }

    private static Dictionary<string, SavedMap> ReadSaved(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, SavedMap>>(File.ReadAllText(path)) ?? [] : []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    private static async Task SaveAsync(ToolRunContext ctx, string narrativePath, NarrativeColumnMap map, Dictionary<string, SavedMap> saved, CancellationToken ct)
    {
        saved[map.HeaderHash] = new SavedMap(Path.GetFileName(narrativePath),
            map.Columns.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value), DateTime.Now);
        try
        {
            var target = MapPath(ctx);
            ctx.Writer.EnsureFolder(Path.GetDirectoryName(target)!);
            await ctx.Writer.WriteAllBytesAsync(target, JsonSerializer.SerializeToUtf8Bytes(saved, JsonOut), ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SafeWriteException)
        {
            ctx.Log.Warning("narrative: the column mapping could not be saved (" + e.Message + "); you'll be asked again next time.");
        }
    }
}
