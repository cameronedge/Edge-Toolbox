using System.Text.RegularExpressions;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Cad;
using Toolbox.Documents.Excel;
using Toolbox.Tools.CutSheets;
using Toolbox.Tools.Narrative;
using Toolbox.Tools.Prompts;
using Toolbox.Tools.Scope;

namespace Toolbox.Tools.Materials;

/// <summary>
/// Finish &amp; Hardware Package (spec 5.1): one pipeline from the arch set / takeoff PDF to the reviewed materials
/// workbook, the schedule entry DWGs, the populated schedules and the cut sheets.
/// <list type="number">
/// <item>Intake: find the finish schedule sheets; the user confirms them (gate "sheets").</item>
/// <item>Scope: takeoff summary pages + TAKEOFF KEY boxes -> in scope / VE / excluded (materials.read-takeoff-scope).</item>
/// <item>Extract: high-resolution tiles of each sheet (materials.extract-finish-schedule).</item>
/// <item>House rules (materials.apply-house-rules); open questions asked one at a time.</item>
/// <item>Typicals (Standard, or All with Options["typicals"]="All").</item>
/// <item>Review gate "list": Materials + Hardware tables.</item>
/// <item>Workbook -> Drafting\6 Materials &amp; Hardware\&lt;Project&gt; Millwork Materials.xlsx.</item>
/// <item>CAD (full AutoCAD only): entry DWGs -> _Assets\Finishes | Hardware, then both schedules re-populated.</item>
/// <item>Cut sheets through ICutSheetBuilder (asked first).</item>
/// </list>
/// Revision mode (the workbook exists and the user picks "Revise"): load it, review, diff, rebuild only what changed.
/// </summary>
public sealed partial class FinishHardwarePackageTool(
    IClaudeClient claude,
    IPdfService pdf,
    IExcelService excel,
    ICadRunner cad,
    IHouseRules houseRules,
    ICutSheetBuilder? cutSheets = null,
    PromptRegistry? prompts = null) : ITool
{
    public const string ToolId = "finish-hardware-package";
    public const string InputPdf = "takeoff";
    public const string InputNarrative = "narrative";
    public const string OptionTypicals = "typicals";
    public const string OptionEntryTemplates = "entryTemplates";
    public const string NoCadMessage = "Excel list saved; CAD steps need full AutoCAD.";
    public const string ReviseOption = "Revise existing list";
    public const string FreshOption = "Start fresh";

    private readonly PromptRegistry _prompts = prompts ?? PromptRegistry.Default;

    public ToolInfo Info { get; } = new(
        ToolId, Department.Engineering, "Materials", "Finish & Hardware Package",
        "Reads the takeoff scope and the arch finish schedules into a reviewed Materials / Hardware list with Edge house " +
        "rules and typicals, then builds the schedule entry DWGs, populates the schedules in CAD and gathers cut sheets. " +
        "CAD steps run only where full AutoCAD is installed.",
        "materials", NeedsFullAutoCad: false,
        [
            new(InputPdf, "Arch drawings or millwork takeoff", [".pdf"], FolderStandard.ArchPdfs, "*Takeoff*.pdf"),
            new(InputNarrative, "Scope narrative", [".xlsx", ".xlsm"],
                FolderStandard.Narratives, "*Narrative*.xls*", Required: false),
        ]);

    public static string WorkbookName(IProjectContext p) => $"{p.Name} Millwork Materials.xlsx";

    public async Task<ToolOutcome> RunAsync(ToolRunContext ctx, CancellationToken ct = default)
    {
        var outputs = new List<WriteResult>();
        var notes = new List<string>();
        var rules = houseRules.ForProject(ctx.Project);
        var workbookPath = Path.Combine(ctx.Project.PathOf(FolderStandard.MaterialsHardware), WorkbookName(ctx.Project));

        // ---- revision or fresh ----
        List<PackageRow>? existing = null;
        bool revise = false;
        if (File.Exists(workbookPath))
        {
            ctx.Log.Input(workbookPath);
            var answer = await ctx.Host.AskAsync(new Question("mode",
                $"\"{Path.GetFileName(workbookPath)}\" already exists. Revise the existing list or start fresh?",
                [ReviseOption, FreshOption], AllowOther: false), ct);
            revise = !answer.Equals(FreshOption, StringComparison.OrdinalIgnoreCase);
            ctx.Log.Gate("mode", revise ? "revise" : "fresh");
            try { existing = MaterialsWorkbookReader.Read(excel, workbookPath); }
            catch (Exception e) when (e is IOException or InvalidDataException or KeyNotFoundException or InvalidOperationException)
            {
                if (revise) throw new InvalidOperationException($"The existing list couldn't be read: {e.Message}", e);
                ctx.Log.Warning("Existing list unreadable; removed entries can't be detected.");
            }
        }

        List<PackageRow> proposed;
        var outOfScope = new List<OutOfScopeEntry>();
        if (revise)
        {
            proposed = existing!;
            ctx.Host.Progress($"Loaded the existing list: {proposed.Count(r => r.Kind == PackageKind.Material)} materials, " +
                              $"{proposed.Count(r => r.Kind == PackageKind.Hardware)} hardware.", 0.1);
        }
        else
        {
            var built = await BuildListAsync(ctx, rules, notes, outOfScope, ct);
            if (built is null) return Stop(ctx, "Stopped at the sheet check; nothing was written.");
            proposed = built;
        }

        // ---- 6. review gate ----
        ct.ThrowIfCancellationRequested();
        ctx.Host.Progress("Waiting for your review of the Materials and Hardware lists...", 0.6);
        var review = await ctx.Host.ReviewAsync("Review the materials list", MaterialsReview.ToTables(proposed, rules), ct);
        if (!review.Approved) return Stop(ctx, "List not approved; nothing was written.", "list");
        var approved = MaterialsReview.FromTables(review.Tables, proposed);
        ctx.Log.Gate("list", $"approved: {approved.Count(r => r.Kind == PackageKind.Material)} materials, {approved.Count(r => r.Kind == PackageKind.Hardware)} hardware");
        foreach (var w in MaterialsHouseRuleChecker.Check(MaterialsReview.ToList(approved), rules))
            ctx.Log.Warning($"house rule: {w.Sheet} {w.Tag}: {w.Message}");

        var diff = MaterialsDiff.Compare(existing ?? [], approved);
        if (existing is not null) ctx.Log.Gate("diff", diff.ToString());

        // ---- 7. workbook ----
        ct.ThrowIfCancellationRequested();
        ctx.Host.Progress("Writing the materials workbook...", 0.65);
        ctx.Progress.Working("Writing the materials workbook");
        var temp = Path.Combine(ctx.WorkFolder, $"materials-{Guid.NewGuid():N}.xlsx");
        using (var template = MaterialsPrompts.OpenTemplate())
            new MaterialsWorkbookWriter().Write(template, MaterialsReview.ToList(approved), rules, temp);
        ScopeNoteSheet.Append(temp, OutOfScope.Rows(outOfScope));
        if (outOfScope.Count > 0)
            notes.Add($"Scoped run: {outOfScope.Count(e => e.Group == OutOfScope.NotInScopeGroup)} tag(s) on the schedule outside Edge's scope and " +
                      $"{outOfScope.Count(e => e.Group == OutOfScope.NotFoundGroup)} in-scope tag(s) not found are listed on the \"Out of scope\" sheet.");
        ctx.Writer.EnsureFolder(Path.GetDirectoryName(workbookPath)!);
        var wbResult = await ctx.Writer.CommitAsync(temp, workbookPath, ct);
        ctx.Log.Output(wbResult);
        outputs.Add(wbResult);
        ctx.Host.Progress($"Saved {Path.GetFileName(workbookPath)}" + (wbResult.ArchivedTo is null ? "." : " (the previous copy is in Archive)."), 0.7);

        // ---- 8. CAD ----
        var entryNames = EntryNames(approved);
        bool rebuildAll = !revise;
        var toBuild = rebuildAll ? approved.ToList() : diff.Added.Concat(diff.Changed.Select(c => c.New)).ToList();
        if (!cad.IsAvailable)
        {
            ctx.Host.Progress(NoCadMessage, 0.75);
            ctx.Log.Warning(NoCadMessage);
            notes.Add(NoCadMessage);
        }
        else
        {
            await RunCadAsync(ctx, approved, toBuild, diff.Removed, entryNames, outputs, notes, ct);
        }

        // ---- 9. cut sheets ----
        ct.ThrowIfCancellationRequested();
        var cutRows = (rebuildAll ? approved : toBuild).Select(r => (r, entryNames[r.Key])).ToList();
        if (cutSheets is null)
        {
            notes.Add("Cut sheets skipped: the cut sheet builder isn't available in this build.");
            ctx.Log.Warning("cut sheets skipped: no ICutSheetBuilder registered");
        }
        else if (cutRows.Count == 0)
        {
            notes.Add("Cut sheets: nothing changed, so none were rebuilt.");
        }
        else if (await ctx.Host.ConfirmAsync($"Gather cut sheets for {cutRows.Count} item(s) now? This can take several minutes.", ct))
        {
            ctx.Log.Gate("cutsheets", "yes");
            ctx.Host.Progress($"Gathering cut sheets for {cutRows.Count} item(s)...", 0.9);
            ctx.Progress.Working($"Gathering cut sheets for {cutRows.Count} items");
            var res = await cutSheets.BuildAsync(ctx, CutSheetItems.Build(cutRows), ctx.Project.Name, ct);
            outputs.AddRange(res.Outputs);
            notes.Add($"Cut sheets: {res.FromLibrary.Count} from the library, {res.Downloaded.Count} downloaded, " +
                      $"{res.AiGenerated.Count} AI GEN, {res.Skipped.Count} skipped.");
        }
        else
        {
            ctx.Log.Gate("cutsheets", "no");
            notes.Add("Cut sheets not run (you chose to skip them).");
        }

        ctx.Host.Progress("Done.", 1.0);
        var summary = $"{(revise ? "Revised" : "Built")} the materials list: {approved.Count(r => r.Kind == PackageKind.Material)} materials, " +
                      $"{approved.Count(r => r.Kind == PackageKind.Hardware)} hardware" +
                      (existing is not null ? $" ({diff})" : "") + ". " + string.Join(" ", notes);
        return new ToolOutcome(true, summary.Trim(), outputs);
    }

    // The host completes / fails the run scope; the tool only records gates, inputs, outputs and warnings.
    private static ToolOutcome Stop(ToolRunContext ctx, string message, string? gate = null)
    {
        if (gate is not null) ctx.Log.Gate(gate, "declined");
        ctx.Host.Progress(message, 1.0);
        return new ToolOutcome(false, message, []);
    }

    /// <summary>Per-run scope bookkeeping (the tool instance may be shared, so nothing run-specific lives in fields).</summary>
    private sealed class RunState
    {
        public HashSet<string> NarrativeTags { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> NarrativeConflicts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool AllInScope { get; set; }
    }

    // =====================================================================================================
    // Stages 1-5
    // =====================================================================================================

    private async Task<List<PackageRow>?> BuildListAsync(ToolRunContext ctx, HouseRules rules, List<string> notes, List<OutOfScopeEntry> outOfScope,
        CancellationToken ct)
    {
        if (!ctx.Inputs.TryGetValue(InputPdf, out var pdfPath) || !File.Exists(pdfPath))
            throw new FileNotFoundException("Choose the arch set or millwork takeoff PDF.", pdfPath);
        ctx.Log.Input(pdfPath);

        // ---- 1. intake ----
        ctx.Host.Progress("Reading the PDF to find the finish schedule sheets...", 0.02);
        ctx.Progress.Working("Reading the PDF to find the finish schedule sheets");
        using var doc = pdf.Open(pdfPath);
        var candidates = FinishSheetFinder.FindScheduleSheets(doc, ct);
        var sheetTable = new ReviewTable
        {
            Title = "Finish schedule sheets",
            Columns = ["Page", "Sheet", "Title", "Use"],
            ReadOnlyColumns = ["Page", "Sheet", "Title"],
            Rows = candidates.Select(c => new Dictionary<string, string>
            {
                ["Page"] = (c.PageIndex + 1).ToString(), ["Sheet"] = c.Sheet ?? "", ["Title"] = c.Title, ["Use"] = c.Use ? "Y" : "N",
            }).ToList(),
        };
        for (int i = 0; i < candidates.Count; i++)
            if (!candidates[i].Use) sheetTable.Flags[i] = candidates[i].Reason + "; set Use to Y to read it";
        var sheetReview = await ctx.Host.ReviewAsync("Confirm the finish schedule sheets", [sheetTable], ct);
        if (!sheetReview.Approved) { ctx.Log.Gate("sheets", "declined"); return null; }
        var chosen = new List<(int Page, string Name)>();
        foreach (var r in sheetReview.Tables[0].Rows)
        {
            if (!(r.TryGetValue("Use", out var u) && u.Trim().StartsWith('Y'))) continue;
            if (!int.TryParse(r.GetValueOrDefault("Page"), out var pg) || pg < 1 || pg > doc.PageCount) continue;
            var name = r.GetValueOrDefault("Sheet") is { Length: > 0 } s ? s : $"p{pg}";
            chosen.Add((pg - 1, name));
        }
        ctx.Log.Gate("sheets", chosen.Count == 0 ? "none" : string.Join(",", chosen.Select(c => c.Name)));
        if (chosen.Count == 0) throw new InvalidOperationException("No finish schedule sheet was chosen, so there is nothing to read.");

        // ---- 2. scope ----
        ct.ThrowIfCancellationRequested();
        var state = new RunState();
        // scoped: the confirmed scope.json decides; the takeoff is read only for the tags it leaves open
        var confirmed = ScopeOptions.Confirmed(ctx.Project, ctx.Options, ScopeDomain.Finish);
        ScopeDecisions scope;
        ProjectScope? usedScope = null;
        ScheduleInventory? inventory = null;
        if (confirmed is not null)
        {
            inventory = ScheduleInventory.ForFinish(doc, chosen.Select(c => c.Page));
            (scope, usedScope) = await ReadScopedAsync(ctx, doc, chosen, confirmed, inventory, ct);
        }
        else scope = await ReadScopeAsync(ctx, doc, chosen, state, notes, ct);
        var allow = usedScope?.InScope(ScopeKind.Tag) is { Count: > 0 } al ? al : null;

        // ---- 3. extract ----
        var allRows = new List<FinishScheduleRow>();
        var reviewerNotes = new List<string>();
        for (int i = 0; i < chosen.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (page, name) = chosen[i];
            var area = ScheduleTiler.AreaFor(doc, page, ScheduleArea.Finish);
            var areas = new ScopedAreas([area], false, "", []);
            IReadOnlyCollection<string>? allowHere = null;
            if (allow is not null)
            {
                allowHere = ScopeBuilder.AllowOnSheet(allow, inventory!.Tags, name);
                areas = allowHere.Count == 0 ? new ScopedAreas([], false, "no in-scope tags on this sheet", [])
                    : ScheduleRows.Bands(doc, page, area, ScheduleRows.IsMark, allowHere);
                ctx.Log.Gate($"finish {name}", areas.Regions.Count == 0 ? "no in-scope tags on this sheet; not read"
                    : (areas.Scoped ? "row bands: " : "whole schedule: ") + areas.Reason + $"; {allowHere.Count} allowed");
                if (areas.Regions.Count == 0) continue;
            }
            ctx.Host.Progress($"Reading the {name} schedule at high resolution ({i + 1} of {chosen.Count})...", 0.15 + 0.25 * i / chosen.Count);
            ctx.Progress.Report($"Reading the {name} finish schedule", i, chosen.Count);
            var tiles = await ScheduleTiler.RenderAreasAsync(doc, page, name, areas.Regions, areas.Scoped, ct);
            var res = await AskAsync(ctx, MaterialsPrompts.ExtractFinishSchedule(tiles, name, _prompts, allow: allowHere), ct);
            var ex = MaterialsPrompts.ParseExtraction(res.Json);
            allRows.AddRange(ex.Rows);
            reviewerNotes.AddRange(ex.ReviewerNotes.Select(n => $"{name}: {n}"));
        }
        foreach (var n in reviewerNotes) ctx.Log.Warning("reader note: " + n);
        var merged = allRows
            .Where(r => !string.IsNullOrWhiteSpace(r.Mark))
            .GroupBy(r => r.Mark.Trim().ToUpperInvariant())
            .Select(g => g.OrderByDescending(r => r.Confidence).First() with { Mark = g.Key })
            .ToList();
        if (usedScope is not null && allow is not null)
        {
            // safety net: tags outside the scope are listed on the "Out of scope" sheet, in-scope tags not found flagged
            outOfScope.AddRange(OutOfScope.From(ScopeBuilder.Against(ScopeDomain.Finish, usedScope, inventory!)));
            foreach (var r in merged.Where(r => !allow.Contains(r.Mark)).ToList())
            {
                merged.Remove(r);
                if (!inventory!.Tags.ContainsKey(r.Mark))
                    outOfScope.Add(new OutOfScopeEntry(OutOfScope.NotInScopeGroup, "Tag", r.Mark, "", "read from the schedule, not in Edge's scope"));
            }
        }
        ctx.Progress.Report("Read the finish schedules", chosen.Count, chosen.Count);
        ctx.Host.Progress($"Read {merged.Count} schedule marks.", 0.4);

        if (state.AllInScope)
            foreach (var mk in merged.Select(r => r.Mark)) scope.Status.TryAdd(mk, ScopeStatus.InScope);
        // Marks the takeoff never mentions are not Edge scope (the takeoff is the scope source).
        else if (scope.Status.Count > 0)
        {
            int notMentioned = 0;
            foreach (var mk in merged.Select(r => r.Mark))
                if (!scope.Status.ContainsKey(mk))
                {
                    // Cabinet hardware marks (AHD-01...) are rarely tagged on takeoff lines but are usually Edge's:
                    // ask instead of dropping them (live WACC run: AHD-01/02 were silently excluded).
                    scope.Status[mk] = IsCabinetHardwareMark(mk) ? ScopeStatus.Unknown : ScopeStatus.Excluded;
                    notMentioned++;
                }
            if (notMentioned > 0) ctx.Log.Gate("scope", $"{notMentioned} scheduled marks not in the takeoff treated as out of scope");
        }

        // ---- 4. house rules ----
        ct.ThrowIfCancellationRequested();
        var extraction = new FinishScheduleExtraction(string.Join(",", chosen.Select(c => c.Name)), merged, reviewerNotes);
        ctx.Host.Progress("Applying Edge house rules...", 0.45);
        ctx.Progress.Working("Claude is applying Edge house rules");
        var ruled = MaterialsPrompts.ParseHouseRules((await AskAsync(ctx, MaterialsPrompts.ApplyHouseRules(extraction, scope, rules, _prompts), ct)).Json);
        if (ruled.Questions.Count > 0)
        {
            int asked = 0;
            foreach (var q in ruled.Questions)
            {
                ct.ThrowIfCancellationRequested();
                var tag = q.Tag.Trim().ToUpperInvariant();
                var a = await ctx.Host.AskAsync(new Question($"rule-{tag}-{asked}", $"{tag}: {q.Question}", q.Options), ct);
                asked++;
                if (string.IsNullOrWhiteSpace(a)) continue;
                scope.Answers[tag] = scope.Answers.TryGetValue(tag, out var prev) ? prev + "; " + a.Trim() : a.Trim();
                ctx.Log.Gate($"question {tag}", "answered");
            }
            if (scope.Answers.Count > 0)
            {
                ctx.Host.Progress("Applying your answers...", 0.5);
                ctx.Progress.Working("Claude is applying your answers");
                ruled = MaterialsPrompts.ParseHouseRules((await AskAsync(ctx, MaterialsPrompts.ApplyHouseRules(extraction, scope, rules, _prompts), ct)).Json);
            }
        }
        foreach (var o in ruled.Omitted) ctx.Log.Gate($"omitted {o.Tag}", o.Reason);
        var rows = MaterialsReview.FromRuled(ruled);
        foreach (var q in ruled.Questions.Where(q => !scope.Answers.ContainsKey(q.Tag.Trim())))
        {
            var row = rows.FirstOrDefault(r => r.Tag.Equals(q.Tag.Trim(), StringComparison.OrdinalIgnoreCase));
            if (row is not null && !row.Flags.Contains("RULE_CHECK")) row.Flags.Add("RULE_CHECK");
        }
        ApplyNarrativeFlags(ctx, rows, scope, state);

        // ---- 5. typicals ----
        var mode = ctx.Options.TryGetValue(OptionTypicals, out var m) && m.Equals(Typicals.All, StringComparison.OrdinalIgnoreCase) ? Typicals.All : Typicals.Standard;
        var (withTypicals, addM, addH) = Typicals.Add(rows, mode);
        ctx.Host.Progress($"Added Edge typicals ({mode}): {addM} materials, {addH} hardware.", 0.55);
        return withTypicals;
    }

    /// <summary>The takeoff summary pages and TAKEOFF KEY crops (low resolution) with their vector text.</summary>
    private static async Task<(List<(byte[] Png, string Label)> Images, string Text)> TakeoffImagesAsync(IPdfDocument doc,
        IReadOnlyList<(int Page, string Name)> chosen, CancellationToken ct)
    {
        var images = new List<(byte[] Png, string Label)>();
        var text = new System.Text.StringBuilder();
        foreach (var p in FinishSheetFinder.FindTakeoffSummaryPages(doc))
        {
            ct.ThrowIfCancellationRequested();
            images.Add((await doc.RenderPngAsync(p, 1600, null, ct), $"takeoff page {p + 1}"));
            text.AppendLine($"--- takeoff page {p + 1} ---").AppendLine(FinishSheetFinder.TextIn(doc, p));
        }
        foreach (var (page, name) in chosen)
        {
            if (FinishSheetFinder.TakeoffKeyRegion(doc, page) is not { } key) continue;
            images.Add((await doc.RenderPngAsync(page, 900, key, ct), $"sheet {name} EDGE TAKEOFF KEY"));
            text.AppendLine($"--- sheet {name} TAKEOFF KEY ---").AppendLine(FinishSheetFinder.TextIn(doc, page, key));
        }
        return (images, text.ToString());
    }

    /// <summary>
    /// Scope for a scoped run: the confirmed scope's decisions. The takeoff (materials.read-takeoff-scope, standard tier,
    /// low-resolution images) is read only when the schedule shows tags the confirmed scope doesn't decide, and its
    /// answer is used for those tags only.
    /// </summary>
    private async Task<(ScopeDecisions, ProjectScope)> ReadScopedAsync(ToolRunContext ctx, IPdfDocument doc, IReadOnlyList<(int Page, string Name)> chosen,
        ProjectScope confirmed, ScheduleInventory inventory, CancellationToken ct)
    {
        var merged = confirmed.Clone();
        var open = inventory.Tags.Keys.Where(t => merged.Find(ScopeKind.Tag, t) is null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ScopeDecisions Decisions()
        {
            var dd = ScopeBuilder.ToDecisions(merged);
            dd.VeSubstitutions.AddRange(merged.VeSubstitutions);
            return dd;
        }
        if (open.Count == 0 && merged.TakeoffRead is not null)
        {
            ctx.Log.Gate("scope", $"confirmed scope covers all {inventory.Tags.Count} tags on the schedule and holds the takeoff; the takeoff was not read again");
            return (Decisions(), merged);
        }
        var (images, text) = await TakeoffImagesAsync(doc, chosen, ct);
        if (images.Count == 0)
        {
            if (open.Count > 0)
                ctx.Log.Gate("scope", $"{open.Count} tag(s) not in the confirmed scope and no takeoff in the PDF; they are listed as out of scope");
            return (Decisions(), merged);
        }
        // read once per scope: the tags the scope leaves open get the takeoff's decision; the VE substitutions are kept
        ctx.Host.Progress($"Reading the takeoff scope ({open.Count} tag(s) the confirmed scope leaves open)...", 0.1);
        ctx.Progress.Working("Claude is reading the takeoff scope");
        var res = ScopePrompts.Parse((await AskAsync(ctx, ScopePrompts.ReadTakeoffScope(images, text, _prompts), ct)).Json);
        foreach (var n in res.Notes) ctx.Log.Warning("scope note: " + n);
        var d = res.ToDecisions();
        var forOpen = new ScopeDecisions();
        foreach (var (mark, s) in d.Status.Where(kv => open.Contains(kv.Key))) forOpen.Status[mark] = s;
        ScopeBuilder.AddTakeoff(merged, forOpen);
        merged.VeSubstitutions = d.VeSubstitutions.ToList();
        merged.TakeoffRead = DateTime.Now;
        ctx.Log.Gate("scope", $"takeoff read for {open.Count} open tag(s): {forOpen.Status.Count(s => s.Value == ScopeStatus.InScope)} in scope");
        try
        {
            var saved = await ScopeStore.SaveAsync(ctx.Project, ctx.Writer, merged, ct);
            ctx.Log.Output(saved);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SafeWriteException)
        {
            ctx.Log.Warning("scope: the takeoff's decisions could not be saved to scope.json (" + e.Message + ")");
        }
        return (Decisions(), merged);
    }

    private async Task<ScopeDecisions> ReadScopeAsync(ToolRunContext ctx, IPdfDocument doc, IReadOnlyList<(int Page, string Name)> chosen,
        RunState state, List<string> notes, CancellationToken ct)
    {
        state.NarrativeTags = await ReadNarrativeTagsAsync(ctx, ct);
        var (images, text) = await TakeoffImagesAsync(doc, chosen, ct);

        if (images.Count == 0)
        {
            var all = await ctx.Host.ConfirmAsync("No takeoff scope pages or TAKEOFF KEY were found in this PDF. " +
                                                  "Treat every tag on the chosen schedules as in scope?", ct);
            ctx.Log.Gate("scope", all ? "no takeoff: all scheduled tags in scope" : "no takeoff: scope unknown");
            notes.Add("No takeoff scope found in the PDF.");
            state.AllInScope = all;
            var none = new ScopeDecisions(); // filled from the schedule rows after extraction (all in scope), else unknown
            foreach (var t in state.NarrativeTags) none.Status[t] = ScopeStatus.InScope;
            return none;
        }

        ctx.Host.Progress("Reading the takeoff scope (in scope, VE, excluded)...", 0.1);
        ctx.Progress.Working("Claude is reading the takeoff scope");
        var res = await AskAsync(ctx, ScopePrompts.ReadTakeoffScope(images, text.ToString(), _prompts), ct);
        var scope = ScopePrompts.Parse(res.Json);
        foreach (var n in scope.Notes) ctx.Log.Warning("scope note: " + n);
        var d = scope.ToDecisions();
        ctx.Log.Gate("scope", $"{d.Status.Count(s => s.Value == ScopeStatus.InScope)} in scope, " +
                              $"{d.Status.Count(s => s.Value is ScopeStatus.Excluded or ScopeStatus.ByOthers)} excluded, " +
                              $"{d.Status.Count(s => s.Value == ScopeStatus.VeRemoved)} VE removed, {d.VeSubstitutions.Count} VE substitutions");
        foreach (var t in state.NarrativeTags)
            if (d.Status.TryGetValue(t, out var s) && s is ScopeStatus.Excluded or ScopeStatus.VeRemoved or ScopeStatus.ByOthers)
                state.NarrativeConflicts.Add(t);
            else if (!d.Status.ContainsKey(t))
                d.Status[t] = ScopeStatus.Unknown; // narrative names it, takeoff doesn't: a conflict to ask about
        return d;
    }

    private static readonly Regex TagRx = new(@"\b[A-Z]{1,4}-\d{1,4}[A-Z]?\b", RegexOptions.Compiled);

    private static readonly Regex CabinetHardwareRx = new(@"^(AHD|CHW|CH|HW)-?\d", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Arch cabinet-hardware marks (AHD-01, CH-2, HW-04): kept as a scope question when the takeoff doesn't name them.</summary>
    public static bool IsCabinetHardwareMark(string mark) => CabinetHardwareRx.IsMatch(mark.Trim());

    /// <summary>Tags named in the narrative descriptions (mapped by title; pricing is never read).</summary>
    private async Task<HashSet<string>> ReadNarrativeTagsAsync(ToolRunContext ctx, CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!ctx.Inputs.TryGetValue(InputNarrative, out var path) || string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return set;
        ctx.Log.Input(path);
        try
        {
            var n = await NarrativeLoader.LoadAsync(ctx, excel, path, claude, _prompts, ct);
            foreach (var l in n.WorkOrders.SelectMany(w => w.Lines))
                foreach (Match m in TagRx.Matches(l.Description.ToUpperInvariant()))
                    set.Add(m.Value);
        }
        catch (Exception e) when (e is NarrativeLayoutException or IOException or InvalidDataException or KeyNotFoundException)
        {
            ctx.Log.Warning("narrative cross-check skipped: " + e.Message);
        }
        return set;
    }

    private static void ApplyNarrativeFlags(ToolRunContext ctx, List<PackageRow> rows, ScopeDecisions scope, RunState state)
    {
        foreach (var t in state.NarrativeConflicts)
            ctx.Log.Warning($"{t}: the narrative names it but the takeoff leaves it out");
        foreach (var r in rows.Where(r => scope.Status.TryGetValue(r.Tag, out var s) && s == ScopeStatus.Unknown))
            if (!r.Flags.Contains("SCOPE_CONFLICT")) r.Flags.Add("SCOPE_CONFLICT");
    }

    private async Task<ClaudeResult> AskAsync(ToolRunContext ctx, ClaudeRequest req, CancellationToken ct)
    {
        var res = await claude.AskLoggedAsync(ctx.Log, req, ct);
        return res;
    }

    // =====================================================================================================
    // Stage 8: CAD
    // =====================================================================================================

    /// <summary>Entry DWG name (without .dwg) of every row, the way ScheduleEntryWriter names them.</summary>
    private static Dictionary<string, string> EntryNames(IReadOnlyList<PackageRow> rows)
    {
        var names = new Dictionary<string, string>();
        var w = new ScheduleEntryWriter(new NoCad());
        foreach (var kind in new[] { PackageKind.Material, PackageKind.Hardware })
        {
            var ofKind = rows.Where(r => r.Kind == kind && r.Tag.Trim().Length > 0).ToList();
            var files = w.FileNames(ofKind.Select(r => r.ToEntryRow()));
            for (int i = 0; i < ofKind.Count; i++) names.TryAdd(ofKind[i].Key, Path.GetFileNameWithoutExtension(files[i]));
        }
        return names;
    }

    private static string TagOfFile(string file) => Path.GetFileNameWithoutExtension(file).Split(' ', 2)[0].Trim().ToUpperInvariant();

    private async Task RunCadAsync(ToolRunContext ctx, IReadOnlyList<PackageRow> approved, IReadOnlyList<PackageRow> toBuild,
        IReadOnlyList<PackageRow> removed, IReadOnlyDictionary<string, string> entryNames, List<WriteResult> outputs, List<string> notes,
        CancellationToken ct)
    {
        var assets = ctx.Project.PathOf(FolderStandard.Assets);
        var entryWriter = new ScheduleEntryWriter(cad);
        var populator = new SchedulePopulator(cad);
        int built = 0;

        foreach (var kind in new[] { PackageKind.Material, PackageKind.Hardware })
        {
            ct.ThrowIfCancellationRequested();
            var sk = PackageRow.ScheduleKindOf(kind);
            var folderKey = kind == PackageKind.Material ? FolderStandard.AssetsFinishes : FolderStandard.AssetsHardware;
            var folder = ctx.Project.PathOf(folderKey);
            var label = ScheduleEntryWriter.FolderName(sk);
            ctx.Writer.EnsureFolder(folder);

            var current = approved.Where(r => r.Kind == kind).ToList();
            var wanted = new HashSet<string>(current.Select(r => entryNames[r.Key] + ".dwg"), StringComparer.OrdinalIgnoreCase);
            var tags = new HashSet<string>(current.Select(r => r.Tag.Trim().ToUpperInvariant()));
            var existingFiles = SchedulePopulator.EntryFiles(folder);

            // Rebuild the requested rows, plus any unchanged row whose entry file is missing.
            var build = toBuild.Where(r => r.Kind == kind).ToList();
            var buildKeys = new HashSet<string>(build.Select(r => r.Key));
            foreach (var r in current)
                if (!buildKeys.Contains(r.Key) &&!File.Exists(Path.Combine(folder, entryNames[r.Key] + ".dwg"))) build.Add(r);

            // Old entries no longer wanted: superseded names of current tags, and removed tags.
            var removedTags = new HashSet<string>(removed.Where(r => r.Kind == kind).Select(r => r.Tag.Trim().ToUpperInvariant()));
            var stale = existingFiles.Where(f => !wanted.Contains(Path.GetFileName(f)) &&
                                                 (tags.Contains(TagOfFile(f)) || removedTags.Contains(TagOfFile(f)))).ToList();

            if (build.Count > 0)
            {
                var template = EntryTemplate(ctx, folder, sk);
                if (template is null)
                {
                    var msg = $"{label}: entry template \"_Template {(sk == ScheduleKind.Finish ? "Finish" : "Hardware")} Schedule Entry.dwg\" not found; entry DWGs not built.";
                    ctx.Log.Warning(msg);
                    notes.Add(msg);
                    continue;
                }
                ctx.Host.Progress($"AutoCAD: building {build.Count} {label.ToLowerInvariant()} entry DWG(s)...", kind == PackageKind.Material ? 0.75 : 0.8);
                ctx.Progress.Working($"AutoCAD is building {build.Count} {label.ToLowerInvariant()} entry drawings");
                var work = Path.Combine(ctx.WorkFolder, "cad-entries-" + label);
                var batch = await entryWriter.WriteAsync(sk, build.Select(r => r.ToEntryRow()).ToList(), template, work, ct);
                foreach (var f in batch.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!f.Ok) { ctx.Log.Warning($"{label}: AutoCAD didn't write {f.FileName}"); notes.Add($"{f.FileName} was not built (see the log)."); continue; }
                    var r = await ctx.Writer.CommitAsync(f.WorkPath, Path.Combine(folder, f.FileName), ct);
                    ctx.Log.Output(r);
                    outputs.Add(r);
                    built++;
                }
            }

            foreach (var f in stale)
            {
                try
                {
                    var r = await ctx.Writer.ArchiveAsync(f, ct);
                    ctx.Log.Output(r);
                    outputs.Add(r);
                }
                catch (NotSupportedException)
                {
                    var msg = $"\"{Path.GetFileName(f)}\" is no longer on the list; it was left in {label} and left out of the schedule.";
                    ctx.Log.Warning(msg);
                    notes.Add(msg);
                }
            }

            // Populate: every entry now in the folder, minus the stale ones.
            var schedule = Path.Combine(assets, SchedulePopulator.ScheduleFileName(sk));
            if (!File.Exists(schedule))
            {
                var msg = $"{Path.GetFileName(schedule)} not found in _Assets; schedule not populated.";
                ctx.Log.Warning(msg);
                notes.Add(msg);
                continue;
            }
            var staleSet = new HashSet<string>(stale, StringComparer.OrdinalIgnoreCase);
            var entries = SchedulePopulator.EntryFiles(folder).Where(f => !staleSet.Contains(f)).ToList();
            ctx.Host.Progress($"AutoCAD: placing {entries.Count} XREFs in {Path.GetFileName(schedule)}...", kind == PackageKind.Material ? 0.82 : 0.86);
            ctx.Progress.Working($"AutoCAD is placing {entries.Count} XREFs in {Path.GetFileName(schedule)}");
            var pop = await populator.PopulateAsync(sk, assets, Path.Combine(ctx.WorkFolder, "cad-populate-" + label), entries, ct);
            foreach (var w in pop.Warnings) ctx.Log.Warning(w);
            if (!pop.AllOk)
            {
                var msg = $"{Path.GetFileName(schedule)} was not updated: {pop.Rows.Count(r => !r.Ok)} XREF(s) failed (see the log).";
                ctx.Log.Warning(msg);
                notes.Add(msg);
                continue;
            }
            var sr = await ctx.Writer.CommitAsync(pop.WorkSchedulePath, pop.TargetSchedulePath, ct);
            ctx.Log.Output(sr);
            outputs.Add(sr);
        }
        notes.Add($"AutoCAD: {built} entry DWG(s) built, schedules updated.");
    }

    private static string? EntryTemplate(ToolRunContext ctx, string entryFolder, ScheduleKind kind)
    {
        var name = kind == ScheduleKind.Finish ? "_Template Finish Schedule Entry.dwg" : "_Template Hardware Schedule Entry.dwg";
        var inProject = Path.Combine(entryFolder, name);
        if (File.Exists(inProject)) return inProject;
        if (ctx.Options.TryGetValue(OptionEntryTemplates, out var dir) && File.Exists(Path.Combine(dir, name))) return Path.Combine(dir, name);
        return null;
    }

    /// <summary>Only used for file naming (ScheduleEntryWriter.FileNames needs no CAD).</summary>
    private sealed class NoCad : ICadRunner
    {
        public bool IsAvailable => false;
        public Task<CadRunResult> RunScriptAsync(string? dwg, string scriptText, string workFolder, CancellationToken ct = default) =>
            throw new InvalidOperationException("No CAD.");
    }
}
