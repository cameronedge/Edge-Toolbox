using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Excel;
using Toolbox.Tools.Narrative;
using Toolbox.Tools.Prompts;

namespace Toolbox.Tools.WoSetup;

/// <summary>Everything the assignment panel needs. Callbacks run on the tool side (Claude, validation).</summary>
public sealed class WoSetupSession
{
    public required string NarrativeName { get; init; }
    public required IReadOnlyList<WoLine> Lines { get; init; }
    public required IReadOnlyList<WoSpec> WorkOrders { get; init; }
    public required IReadOnlyDictionary<int, string> Assignments { get; init; }
    /// <summary>The builder has a WO Type column (current template); the legacy one has none.</summary>
    public bool HasWoType { get; init; } = true;
    public string BuilderVersion { get; init; } = "current";
    public IReadOnlyList<int> DetectedLevels { get; init; } = [];
    public WoGroupingStyle Style { get; init; } = WoGroupingStyle.ByRoom;
    /// <summary>Null when Claude isn't available (no key): the panel hides the Suggest button.</summary>
    public Func<WoGroupingStyle, IReadOnlyList<WoSpec>, IReadOnlyDictionary<int, string>, CancellationToken, Task<WoSuggestion>>? Suggest { get; init; }
    public Func<IReadOnlyList<WoSpec>, IReadOnlyDictionary<int, string>, WoValidation> Validate =>
        (wos, a) => WoSetupRules.Validate(Lines, wos, a);
}

/// <summary>
/// A host that can show the WO assignment panel (lines on the left, WOs on the right). Hosts without it get the
/// standard review tables instead. Returns null when the user cancels.
/// </summary>
public interface IWoSetupHost
{
    Task<WoAssignment?> AssignWorkOrdersAsync(WoSetupSession session, CancellationToken ct = default);
}

/// <summary>
/// WO Setup: turns a narrative without WOs into a built-out one. The user assigns scope lines to work orders (by hand,
/// quick fills, or Claude's suggestion), then a copy "&lt;name&gt; - Built Out.xlsx" is saved next to the original with
/// column A, the Drafting WO Builder and the WorkOrders rows filled in, every formula kept. The original is never changed.
/// </summary>
public sealed class WoSetupTool : ITool
{
    public const string ToolId = "wo-setup";
    public const string InputNarrative = "narrative";
    public const string GateId = "wo-assignment";
    public const string LinesTitle = "Scope lines";
    public const string WosTitle = "Work orders";
    private const int MaxRounds = 6;

    private readonly IExcelService _excel;
    private readonly IClaudeClient? _claude;
    private readonly PromptRegistry _prompts;
    private readonly IAdjHoursStrategy _adjHours;

    public WoSetupTool() : this(new ExcelService()) { }

    public WoSetupTool(IExcelService excel, IClaudeClient? claude = null, PromptRegistry? prompts = null, IAdjHoursStrategy? adjHours = null)
    {
        _excel = excel;
        _claude = claude;
        _prompts = prompts ?? PromptRegistry.Default;
        _adjHours = adjHours ?? LeaveAdjHoursBlank.Instance;
    }

    public ToolInfo Info { get; } = new(
        ToolId, Department.Engineering, "Packages", "WO Setup",
        "Sets up the work orders in a scope narrative: you pick which scope lines go to which WO, then a Built Out copy is " +
        "saved with the Dwg No column, the Drafting WO Builder and the WorkOrders tab filled in and every formula kept. " +
        "The original narrative is not changed.",
        "list", NeedsFullAutoCad: false,
        [new(InputNarrative, "Scope narrative", [".xlsx", ".xlsm"], FolderStandard.Narratives, "*Narrative*.xls*")]);

    public async Task<ToolOutcome> RunAsync(ToolRunContext ctx, CancellationToken ct = default)
    {
        if (!ctx.Inputs.TryGetValue(InputNarrative, out var path) || !File.Exists(path))
            return Fail(ctx, "Pick the scope narrative workbook (8 Narratives).");
        if (Path.GetFileNameWithoutExtension(path).EndsWith(" - Built Out", StringComparison.OrdinalIgnoreCase))
            ctx.Log.Warning("wo-setup: the input is already a Built Out copy; its existing WOs are kept.");
        ctx.Log.Input(path);

        ctx.Host.Progress("Reading the narrative...", 0.05);
        ctx.Progress.Working("Reading the narrative");
        NarrativeColumnMap map;
        List<WoLine> lines;
        try
        {
            (map, _) = await NarrativeLoader.ResolveMapAsync(ctx, _excel, path, _claude, _prompts, ct).ConfigureAwait(false);
            List<string> w;
            (lines, w) = WoLineReader.Read(_excel, path, map);
            foreach (var x in w) ctx.Log.Warning("wo-setup: " + x);
        }
        catch (NarrativeLayoutException ex) { return Fail(ctx, "The narrative was not read: " + ex.Message); }
        if (!lines.Any(l => l.NeedsAssignment)) return Fail(ctx, "The narrative has no scope lines to assign.");

        BuilderTemplate tpl;
        try
        {
            using var wb = WoWorkbook.OpenRead(path);
            if (!wb.HasSheet(WoWorkbook.BuilderSheet)) return Fail(ctx, $"The workbook has no '{WoWorkbook.BuilderSheet}' sheet.");
            tpl = WoTemplates.ReadBuilder(wb);
            _ = WoTemplates.ReadWorkOrders(wb); // layout check before the user spends time
        }
        catch (WoSetupException ex) { return Fail(ctx, ex.Message); }
        catch (IOException ex) { return Fail(ctx, "The narrative could not be opened: " + ex.Message); }

        var (wos, assignments) = Initial(lines, tpl);
        var session = new WoSetupSession
        {
            NarrativeName = Path.GetFileName(path),
            Lines = lines,
            WorkOrders = wos,
            Assignments = assignments,
            HasWoType = tpl.HasWoType,
            BuilderVersion = tpl.Version,
            DetectedLevels = WoSetupRules.FindLevels(lines, wos),
            Suggest = _claude is null ? null : (style, current, a, c) =>
                WoSetupPrompts.SuggestAsync(_claude, _prompts, ctx.Log, lines, current, a, style, ctx.Progress, c),
        };

        ctx.Host.Progress("Waiting for the WO assignment...", 0.2);
        var choice = ctx.Host is IWoSetupHost panel
            ? await panel.AssignWorkOrdersAsync(session, ct).ConfigureAwait(false)
            : await TablesGateAsync(ctx, session, ct).ConfigureAwait(false);
        if (choice is null)
        {
            ctx.Log.Gate(GateId, "cancelled");
            return new ToolOutcome(false, "Cancelled at the WO assignment. Nothing was written.", []);
        }
        var check = WoSetupRules.Validate(lines, choice.WorkOrders, choice.Assignments);
        if (!check.CanWrite) return Fail(ctx, "Not written: " + string.Join(" ", check.Problems()));
        ctx.Log.Gate(GateId, $"{choice.WorkOrders.Count} WOs, {choice.Assignments.Count(a => !WoSetupRules.IsNa(a.Value))} lines assigned, {choice.Assignments.Count(a => WoSetupRules.IsNa(a.Value))} NA");

        // Write the copy in the work folder, then commit it next to the original through the safe writer.
        ctx.Host.Progress("Building out the workbook...", 0.8);
        ctx.Progress.Working("Building out the workbook");
        var plan = new WoWritePlan(choice.WorkOrders, WoSetupRules.ColumnA(lines, choice.Assignments, choice.NumberHeadings),
            map.Col(NarrativeRole.WorkOrder)!, map.DataStartRow, lines, _adjHours);
        var temp = Path.Combine(ctx.WorkFolder, Guid.NewGuid().ToString("N")[..8] + Path.GetExtension(path));
        WoWriteReport report;
        try { report = WoWorkbookWriter.Write(path, temp, plan); }
        catch (WoSetupException ex) { return Fail(ctx, ex.Message); }
        foreach (var w in report.Warnings) ctx.Log.Warning("wo-setup: " + w);
        var target = WoWorkbookWriter.BuiltOutName(path);
        var result = await ctx.Writer.CommitAsync(temp, target, ct).ConfigureAwait(false);
        ctx.Log.Output(result);

        var summary = $"Saved {Path.GetFileName(result.TargetPath)}: {report.BuilderRows} WOs in the builder ({report.BuilderVersion} layout), " +
                      $"{report.WorkOrdersRows} WorkOrders rows, {report.NarrativeCells} narrative cells numbered.";
        if (result.ArchivedTo is not null) summary += " The previous Built Out copy was archived.";
        if (result.CopyOf is not null) summary += " The Built Out file was open, so a dated copy was saved next to it.";
        if (report.RefErrorsReplaced.Count > 0) summary += $" Replaced #REF! formulas in {string.Join(", ", report.RefErrorsReplaced)}.";
        if (report.RefErrorsRemaining.Count > 0) summary += $" #REF! is still in unused rows: {string.Join(", ", report.RefErrorsRemaining.Take(10))}.";
        if (report.Warnings.Count > 0) summary += " " + string.Join(" ", report.Warnings);
        summary += " Adj Eng Hours is left for the engineer on new rows.";
        ctx.Log.Complete();
        return new ToolOutcome(true, summary, [result]);
    }

    /// <summary>WOs from the builder (plus any narrative WO missing there) and the lines' current column A values.</summary>
    public static (List<WoSpec> Wos, Dictionary<int, string> Assignments) Initial(IReadOnlyList<WoLine> lines, BuilderTemplate tpl)
    {
        var wos = new List<WoSpec>();
        foreach (var r in tpl.Rows)
            if (!wos.Any(w => w.Number.Equals(r.Number, StringComparison.OrdinalIgnoreCase)))
                wos.Add(new WoSpec(r.Number, r.Description, r.Type, WoSetupRules.Parse(r.Number)?.Prefix == "F"));
        var a = new Dictionary<int, string>();
        foreach (var l in lines)
        {
            var e = l.ExistingWo.Trim();
            if (e.Length == 0) continue;
            if (WoSetupRules.IsNa(e)) { if (l.NeedsAssignment) a[l.Row] = WoSetupRules.NoWo; continue; }
            if (!NarrativeLayout.WoIdRx().IsMatch(e)) continue;
            if (!wos.Any(w => w.Number.Equals(e, StringComparison.OrdinalIgnoreCase)))
            {
                var title = lines.FirstOrDefault(x => x.IsHeading && x.ExistingWo.Trim().Equals(e, StringComparison.OrdinalIgnoreCase))?.Description ?? l.Section;
                wos.Add(new WoSpec(e, title, tpl.HasWoType ? WoTypes.DraftAndProd : ""));
            }
            if (l.NeedsAssignment) a[l.Row] = e;
        }
        return (wos, a);
    }

    // ------------------------------------------------------------------ fallback gate (hosts without the panel)

    private static async Task<WoAssignment?> TablesGateAsync(ToolRunContext ctx, WoSetupSession s, CancellationToken ct)
    {
        var wos = s.WorkOrders.ToList();
        var assignments = new Dictionary<int, string>(s.Assignments);
        WoValidation? last = null;
        for (int round = 0; round < MaxRounds; round++)
        {
            var tables = Tables(s, wos, assignments, last);
            var res = await ctx.Host.ReviewAsync(GateId, tables, ct).ConfigureAwait(false);
            if (!res.Approved) return null;
            (wos, assignments) = FromTables(s, res.Tables);
            last = WoSetupRules.Validate(s.Lines, wos, assignments);
            if (last.CanWrite) return new WoAssignment(wos, assignments, s.Style == WoGroupingStyle.ByRoom);
            foreach (var p in last.Problems()) ctx.Log.Warning("wo-setup: " + p);
        }
        return null;
    }

    public static List<ReviewTable> Tables(WoSetupSession s, IReadOnlyList<WoSpec> wos, IReadOnlyDictionary<int, string> assignments, WoValidation? check)
    {
        var lineRows = new List<Dictionary<string, string>>();
        var flags = new Dictionary<int, string>();
        foreach (var l in s.Lines.Where(l => l.NeedsAssignment))
        {
            var a = assignments.TryGetValue(l.Row, out var v) ? v : "";
            if (a.Length == 0) flags[lineRows.Count] = "No WO yet: type a WO number or NA.";
            lineRows.Add(new()
            {
                ["Row"] = l.Row.ToString(), ["Section"] = l.Section, ["Description"] = l.Description, ["Area"] = l.Area,
                ["Scope code"] = l.ScopeCode, ["UoM"] = l.Uom, ["WO"] = a,
            });
        }
        var woRows = wos.Select(w => new Dictionary<string, string>
        {
            ["Number"] = w.Number, ["Description"] = w.Description, ["Type"] = w.Type, ["Floor plan"] = w.FloorPlan ? "yes" : "",
        }).ToList();
        var woFlags = new Dictionary<int, string>();
        if (check is not null)
            for (int i = 0; i < wos.Count; i++)
            {
                if (check.Duplicates.Contains(wos[i].Number, StringComparer.OrdinalIgnoreCase)) woFlags[i] = "Duplicate WO number.";
                else if (check.MissingDescriptions.Contains(wos[i].Number)) woFlags[i] = "Needs a description.";
            }
        return
        [
            new ReviewTable { Title = LinesTitle, Columns = ["Row", "Section", "Description", "Area", "Scope code", "UoM", "WO"],
                ReadOnlyColumns = ["Row", "Section", "Description", "Area", "Scope code", "UoM"], Rows = lineRows, Flags = flags },
            new ReviewTable { Title = WosTitle, Columns = ["Number", "Description", "Type", "Floor plan"], Rows = woRows, Flags = woFlags },
        ];
    }

    public static (List<WoSpec> Wos, Dictionary<int, string> Assignments) FromTables(WoSetupSession s, IReadOnlyList<ReviewTable> tables)
    {
        var wos = new List<WoSpec>();
        foreach (var r in tables.FirstOrDefault(t => t.Title == WosTitle)?.Rows ?? [])
        {
            var no = (r.GetValueOrDefault("Number") ?? "").Trim().ToUpperInvariant();
            if (no.Length == 0) continue;
            wos.Add(new WoSpec(no, (r.GetValueOrDefault("Description") ?? "").Trim(), (r.GetValueOrDefault("Type") ?? "").Trim(),
                (r.GetValueOrDefault("Floor plan") ?? "").Trim().Length > 0 || WoSetupRules.Parse(no)?.Prefix == "F"));
        }
        var a = new Dictionary<int, string>();
        foreach (var r in tables.FirstOrDefault(t => t.Title == LinesTitle)?.Rows ?? [])
            if (int.TryParse(r.GetValueOrDefault("Row"), out var row) && (r.GetValueOrDefault("WO") ?? "").Trim() is { Length: > 0 } v)
                a[row] = WoSetupRules.IsNa(v) ? WoSetupRules.NoWo : v.ToUpperInvariant();
        return (wos, a);
    }

    private static ToolOutcome Fail(ToolRunContext ctx, string message)
    {
        ctx.Log.Warning("wo-setup: " + message);
        return new ToolOutcome(false, message, []);
    }
}
