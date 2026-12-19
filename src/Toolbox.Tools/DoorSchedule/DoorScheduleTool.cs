using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Excel;
using Toolbox.Tools.Materials;
using Toolbox.Tools.Narrative;
using Toolbox.Tools.Prompts;
using Toolbox.Tools.Scope;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Toolbox.Tools.DoorSchedule;

/// <summary>
/// Door Schedule (port of the door-schedule skill): arch door schedule + hardware sets -> the Edge "Door Schedule
/// Template" workbook, cross-checked against Edge's scope lines, with handing read off the enlarged plans.
/// <list type="number">
/// <item>Find the DOOR SCHEDULE / HARDWARE SET sheets and the plan sheets showing the door tags; gate "sheets".</item>
/// <item>Extract (doors.extract-door-schedule, doors.extract-hardware-sets; deep tier, high-resolution cached tiles).</item>
/// <item>Scope cross-check (doors.cross-check-scope when a scope input is given; set tallies always) and the quiz:
/// named sets, separately scoped assemblies, count mismatches, handing source. Defaults are the user's saved choices
/// (Golden Hotel) and are always the FIRST option of each question.</item>
/// <item>Handing from the plans (doors.read-handing on crops around each tag, BHMA); stacked floors inferred and flagged.</item>
/// <item>Review gate "doors": Openings, Hardware sets, Rough openings.</item>
/// <item>Workbook from the template -> Drafting\8 Narratives\&lt;Project&gt; - Door Schedule.xlsx; formulas verified.</item>
/// <item>Summary: openings per set, slabs, door types and the numbered scope mismatches.</item>
/// </list>
/// </summary>
public sealed partial class DoorScheduleTool(IClaudeClient claude, IPdfService pdf, IExcelService excel, PromptRegistry? prompts = null) : ITool
{
    public const string ToolId = "door-schedule";
    public const string InputPdf = "archset";
    public const string InputScope = "scope";
    public const string OptionDate = "date";

    // quiz answers (first option of each question = the default)
    public const string IncludeFlag = "Include them and flag them";
    public const string Exclude = "Leave them out";
    public const string FlagMismatches = "Carry the schedule counts and flag the differences";
    public const string NoFlags = "Carry the schedule counts without flags";
    public const string HandingFromPlans = "Read it from the enlarged plans";
    public const string HandingVif = "Leave it as VIF";
    public const string KeepSeparate = "Keep it as a separate set";

    public const int HandingBatch = 8;
    public const int CropPx = 1400;
    public const double CropPt = 360; // enough of the room around the tag to tell which side is the bath / bedroom
    private const int MaxSheetText = 40000;

    /// <summary>
    /// Openings / set boxes per answer. A part this size is a few thousand output tokens, far under max_tokens, so a large
    /// multifamily schedule is read in parts instead of one answer that gets cut off. A cut-off part keeps its complete
    /// rows and the rest is read in parts half the size, down to the minimum.
    /// </summary>
    public const int DoorPartSize = 60, MinDoorPart = 8, SetPartSize = 12, MinSetPart = 2;
    /// <summary>Guard against a model that keeps saying "more" without returning new rows.</summary>
    public const int MaxParts = 100;

    private readonly PromptRegistry _prompts = prompts ?? PromptRegistry.Default;

    public ToolInfo Info { get; } = new(
        ToolId, Department.Engineering, "Schedules", "Door Schedule",
        "Reads the arch door schedule and hardware sets into Edge's Door Schedule workbook (Opening Schedule, Hardware " +
        "Schedule, Rough Openings, Counts), checks the counts against Edge's scope lines and reads the handing off the " +
        "enlarged plans.",
        "door", NeedsFullAutoCad: false,
        [
            new(InputPdf, "Arch drawings", [".pdf"], FolderStandard.ArchPdfs, "*.pdf"),
            new(InputScope, "Edge scope lines",
                [".png", ".jpg", ".jpeg", ".pdf", ".xlsx", ".xlsm"], FolderStandard.Narratives, "*Narrative*.xls*", Required: false),
        ]);

    public static string WorkbookName(IProjectContext p) => $"{p.Name} - Door Schedule.xlsx";

    public async Task<ToolOutcome> RunAsync(ToolRunContext ctx, CancellationToken ct = default)
    {
        if (!ctx.Inputs.TryGetValue(InputPdf, out var pdfPath) || !File.Exists(pdfPath))
            throw new FileNotFoundException("Choose the arch drawing set PDF.", pdfPath);
        ctx.Log.Input(pdfPath);
        var date = ctx.Options.TryGetValue(OptionDate, out var od) && od.Length > 0 ? od : DateTime.Now.ToString("M/d/yyyy", CultureInfo.InvariantCulture);

        // ---- 1. sheets ----
        ctx.Host.Progress("Reading the PDF to find the door schedule and plan sheets...", 0.02);
        ctx.Progress.Working("Reading the PDF to find the schedule and plan sheets");
        using var doc = pdf.Open(pdfPath);
        await doc.PrefetchAsync(ct);
        var sheets = await ChooseSheetsAsync(ctx, doc, ct);
        if (sheets is null) return Stop(ctx, "Stopped at the sheet check; nothing was written.", "sheets");
        var (schedulePages, planPages) = sheets.Value;
        var scoped = ScopedRun.For(ctx, doc, schedulePages.Select(s => s.Page));
        if (scoped is not null)
            ctx.Log.Gate("scope", $"scoped run: {(scoped.Doors is null ? "every" : scoped.Doors.Count)} door(s) and " +
                                  $"{(scoped.Sets is null ? "every" : scoped.Sets.Count)} set(s) in the confirmed scope");

        // ---- 2. extract ----
        var doorEx = new List<DoorScheduleExtraction>();
        var setEx = new List<HardwareSetsExtraction>();
        for (int i = 0; i < schedulePages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (page, name) = schedulePages[i];
            var text = SheetText(doc, page);
            var (hasDoors, hasSets) = SheetHolds(text);
            ctx.Host.Progress($"Reading sheet {name} at high resolution ({i + 1} of {schedulePages.Count})...", 0.1 + 0.3 * i / schedulePages.Count);
            ctx.Progress.Report($"Reading schedule sheet {name}", i, schedulePages.Count);
            // each schedule is tiled on its own area (crop) of the sheet; the vector text stays the whole sheet
            if (hasDoors)
            {
                // scoped: only the in-scope rows + header (row bands), with the allow-list; else the whole schedule crop
                var (areas, allow) = scoped?.DoorAreas(doc, page, name)
                    ?? (new ScopedAreas([ScheduleTiler.AreaFor(doc, page, ScheduleArea.Doors)], false, "", []), null);
                if (allow is not null)
                    ctx.Log.Gate($"doors {name}", areas.Regions.Count == 0 ? "no in-scope doors on this sheet; not read"
                        : (areas.Scoped ? "row bands: " : "whole schedule: ") + areas.Reason + $"; {allow.Count} allowed");
                if (areas.Regions.Count > 0)
                {
                    var tiles = await ScheduleTiler.RenderAreasAsync(doc, page, name, areas.Regions, areas.Scoped, ct);
                    var m = new DoorPartMerger(name);
                    // a schedule with more tags than one part holds is read in parts from the start: cache the tiles
                    bool dense = (allow?.Count ?? DoorSheetFinder.TagLikeWords(doc, [page]).Count) > DoorPartSize;
                    await ReadInPartsAsync(ctx, m, (read, limit) => DoorPrompts.ExtractDoorSchedule(tiles, name, text, read, limit, _prompts, allow),
                        "door schedule", "openings", name, DoorPartSize, MinDoorPart, dense, ct);
                    doorEx.Add(m.ToExtraction());
                }
            }
            if (hasSets)
            {
                var (areas, allow) = scoped?.SetAreas(doc, page, name)
                    ?? (new ScopedAreas([ScheduleTiler.AreaFor(doc, page, ScheduleArea.HardwareSets)], false, "", []), null);
                if (allow is not null)
                    ctx.Log.Gate($"sets {name}", areas.Regions.Count == 0 ? "no in-scope sets on this sheet; not read"
                        : (areas.Scoped ? "set boxes: " : "whole schedule: ") + areas.Reason + $"; {allow.Count} allowed");
                if (areas.Regions.Count > 0)
                {
                    var tiles = await ScheduleTiler.RenderAreasAsync(doc, page, name, areas.Regions, areas.Scoped, ct);
                    var m = new SetPartMerger();
                    bool dense = (allow?.Count ?? SetHeadingRx().Matches(text).Count) > SetPartSize;
                    await ReadInPartsAsync(ctx, m, (read, limit) => DoorPrompts.ExtractHardwareSets(tiles, name, text, read, limit, _prompts, allow),
                        "hardware sets", "set boxes", name, SetPartSize, MinSetPart, dense, ct);
                    setEx.Add(m.ToExtraction());
                }
            }
        }
        ctx.Progress.Report("Read the schedule sheets", schedulePages.Count, schedulePages.Count);
        var w = DoorScheduleLogic.Assemble(ctx.Project.Name, date, doorEx, setEx);
        foreach (var n in w.ReviewerNotes) ctx.Log.Warning("reader note: " + n);
        // safety net: what the scope leaves out is listed on the "Out of scope" sheet, never dropped silently
        var outOfScope = new List<OutOfScopeEntry>();
        if (scoped is not null)
        {
            outOfScope.AddRange(OutOfScopeEntries(scoped));
            outOfScope.AddRange(ApplyScope(w, scoped));
        }
        if (w.Data.Doors.Count == 0) throw new InvalidOperationException("No doors were read from the chosen sheets.");
        ctx.Host.Progress($"Read {w.Data.Doors.Count} doors and {w.Data.Sets.Count} hardware sets.", 0.4);

        // ---- 3. scope + quiz ----
        ct.ThrowIfCancellationRequested();
        await AskNamedSetsAsync(ctx, w, ct);
        var scope = await CrossCheckScopeAsync(ctx, w, scoped, ct);
        var mismatches = DoorScheduleLogic.TallyMismatches(w).Concat(scope.Mismatches).ToList();
        await AskAssembliesAsync(ctx, w, scope, ct);
        if (mismatches.Count > 0 || scope.AddedScope.Count > 0)
        {
            var list = string.Join("\n", mismatches.Select((m, i) => $"{i + 1}) {m}"));
            var added = scope.AddedScope.Count == 0 ? "" : "\nNot allowed by Edge's scope: " + string.Join(", ", scope.AddedScope.Select(a => $"{a.ItemDesc}{(a.Set is null ? "" : " (" + a.Set + ")")}"));
            var a = await ctx.Host.AskAsync(new Question("mismatches",
                $"The counts don't all agree:\n{list}{added}\nThe workbook counts come from the Opening Schedule. Flag the differences in the notes?",
                [FlagMismatches, NoFlags]), ct);
            bool flag = !a.Equals(NoFlags, StringComparison.OrdinalIgnoreCase);
            ctx.Log.Gate("mismatches", flag ? "flag" : "no flags");
            if (flag)
            {
                int n = DoorScheduleLogic.MarkAddedScope(w, scope.AddedScope);
                foreach (var m in mismatches.Where(m => m.Item.StartsWith("Set #", StringComparison.Ordinal)))
                {
                    var set = m.Item.Split(' ')[1];
                    foreach (var d in w.Data.Doors.Where(d => d.Hw == set)) w.Flag(d.Door, $"set {set}: {m}");
                }
                if (n > 0) ctx.Host.Progress($"Marked {n} item(s) as added scope.", 0.45);
            }
        }

        // ---- 4. handing ----
        ct.ThrowIfCancellationRequested();
        var missing = w.Data.Doors.Where(d => !DoorScheduleLogic.IsHanding(d.Handing)).ToList();
        if (missing.Count > 0)
        {
            var src = await ctx.Host.AskAsync(new Question("handing",
                $"{missing.Count} door(s) have no handing on the schedule. Read the handing from the enlarged plans, or leave it as VIF?",
                [HandingFromPlans, HandingVif]), ct);
            bool plans = !src.Equals(HandingVif, StringComparison.OrdinalIgnoreCase);
            ctx.Log.Gate("handing", plans ? "plans" : "VIF");
            if (plans) await ReadHandingAsync(ctx, doc, w, planPages, ct);
            foreach (var d in w.Data.Doors.Where(d => !DoorScheduleLogic.IsHanding(d.Handing)).ToList())
            {
                w.ReplaceDoor(d, d with { Handing = "VIF" });
                if (plans) w.Flag(d.Door, "handing not found on the plans (VIF)");
            }
        }

        // ---- 5. review ----
        ct.ThrowIfCancellationRequested();
        ctx.Host.Progress("Waiting for your review of the openings, hardware sets and rough openings...", 0.75);
        var review = await ctx.Host.ReviewAsync("Review the door schedule", DoorReview.ToTables(w), ct);
        if (!review.Approved) return Stop(ctx, "Door schedule not approved; nothing was written.", "doors");
        var data = DoorReview.FromTables(review.Tables, w.Data);
        ctx.Log.Gate("doors", $"approved: {data.Doors.Count} openings, {data.Sets.Count} sets");

        // ---- 6. workbook ----
        ct.ThrowIfCancellationRequested();
        ctx.Host.Progress("Writing the door schedule workbook...", 0.85);
        ctx.Progress.Working("Writing the door schedule workbook");
        var temp = Path.Combine(ctx.WorkFolder, $"doors-{Guid.NewGuid():N}.xlsx");
        DoorScheduleWriteResult written;
        using (var t = DoorScheduleTemplate.Open())
            written = new DoorScheduleWorkbookWriter().Write(t, data, temp);
        ScopeNoteSheet.Append(temp, OutOfScope.Rows(outOfScope));
        foreach (var x in written.Warnings) ctx.Log.Warning(x);
        var problems = DoorScheduleWorkbookWriter.Verify(temp, out var checkedCount, out var evaluated);
        foreach (var p in problems) ctx.Log.Warning($"formula {p.Sheet}!{p.Cell}: {p.Problem} ({p.Formula})");
        var target = Path.Combine(ctx.Project.PathOf(FolderStandard.Narratives), WorkbookName(ctx.Project));
        ctx.Writer.EnsureFolder(Path.GetDirectoryName(target)!);
        var result = await ctx.Writer.CommitAsync(temp, target, ct);
        ctx.Log.Output(result);

        // ---- 7. summary ----
        ctx.Host.Progress("Done.", 1.0);
        var perSet = data.Sets.Where(s => s.Set is not null).Select(s => $"{s.Set}: {data.Doors.Count(d => d.Hw == s.Set)}");
        var summary = new List<string>
        {
            $"Saved {Path.GetFileName(target)}{(result.ArchivedTo is null ? "" : " (the previous copy is in Archive)")}: {written.Doors} openings " +
            $"({string.Join(", ", perSet)}), {written.Slabs} slabs, {written.Types} door types.",
        };
        if (problems.Count > 0) summary.Add($"Formula check: {problems.Count} problem(s) in {checkedCount} formulas (see the log).");
        else summary.Add($"Formula check: {checkedCount} formulas OK ({evaluated} evaluated).");
        if (w.InferredHanding.Count > 0) summary.Add($"Handing inferred from the stack below/above for {string.Join(", ", w.InferredHanding)}.");
        if (written.Warnings.Count > 0) summary.Add($"{written.Warnings.Count} layout warning(s) (see the log).");
        if (mismatches.Count > 0)
            summary.Add("Scope mismatches:\n" + string.Join("\n", mismatches.Select((m, i) => $"{i + 1}. {m}")));
        if (outOfScope.Count > 0)
        {
            int left = outOfScope.Count(e => e.Group == OutOfScope.NotInScopeGroup), notFound = outOfScope.Count - left;
            summary.Add($"Scoped run: {left} item(s) on the schedule outside Edge's scope" +
                        (notFound > 0 ? $" and {notFound} in-scope item(s) not found on the schedule" : "") + " are listed on the \"Out of scope\" sheet.");
        }
        return new ToolOutcome(true, string.Join("\n", summary), [result]);
    }

    private static ToolOutcome Stop(ToolRunContext ctx, string message, string gate)
    {
        ctx.Log.Gate(gate, "declined");
        ctx.Host.Progress(message, 1.0);
        return new ToolOutcome(false, message, []);
    }

    private async Task<ClaudeResult> AskAsync(ToolRunContext ctx, ClaudeRequest req, CancellationToken ct)
    {
        var res = await claude.AskLoggedAsync(ctx.Log, req, ct);
        return res;
    }

    [GeneratedRegex(@"HARDWARE\s+SET|HDW\s+SET|HW\s+SET", RegexOptions.IgnoreCase)]
    private static partial Regex SetHeadingRx();

    /// <summary>
    /// Reads one sheet's door schedule or hardware sets in parts: each answer holds at most <paramref name="limit"/> rows
    /// and is told which rows are already read; parts are merged and de-duplicated by the merger. An answer cut off at
    /// max_tokens keeps its complete rows and the rest is asked for in smaller parts (never the same whole request again).
    /// </summary>
    private async Task ReadInPartsAsync(ToolRunContext ctx, IPartMerger merger, Func<IReadOnlyCollection<string>, int, ClaudeRequest> build,
        string what, string unit, string sheet, int limit, int minLimit, bool cache, CancellationToken ct)
    {
        for (int part = 1; ; part++)
        {
            ct.ThrowIfCancellationRequested();
            if (part > MaxParts)
            {
                merger.Note($"the {what} was read in {MaxParts} parts and stopped there; check the sheet for {unit} that are missing");
                return;
            }
            if (part > 1) ctx.Host.Progress($"Reading the {what} on {sheet}, part {part} ({merger.Keys.Count} {unit} so far)...", null);
            var req = build(merger.Keys.ToList(), limit) with { CacheParts = cache };
            ClaudeResult res;
            try
            {
                res = await AskAsync(ctx, req, ct);
            }
            catch (ClaudeInvalidOutputException e) when (e.Truncated)
            {
                int kept = merger.Salvage(e.PartialText);
                ctx.Log.Warning($"{what} on {sheet}: part {part} ({limit} {unit} max) was cut off at the answer limit; " +
                                $"kept {kept} complete row(s), reading the rest in smaller parts");
                if (kept == 0 && limit <= minLimit)
                    throw new DoorScheduleReadException(
                        $"The {what} on {sheet} is too large to read in one pass, and Claude's answer was still cut off when it was read " +
                        $"{minLimit} {unit} at a time ({merger.Keys.Count} {unit} were read before it stopped). Nothing was written. " +
                        $"Run it again; if it stops here again, split {sheet} so each schedule table is on its own PDF page and choose " +
                        "those pages, or send the run log to the admin.", e);
                limit = Math.Max(minLimit, limit / 2);
                cache = true; // the next parts re-send the same tiles
                continue;
            }
            catch (ClaudeInvalidOutputException e)
            {
                throw new DoorScheduleReadException(
                    $"Claude's reading of the {what} on {sheet} came back malformed twice, so the run stopped ({merger.Keys.Count} {unit} " +
                    "were read before it). Nothing was written. Run it again; if it keeps failing on this sheet, send the run log to the admin.", e);
            }
            int added = merger.Accept(res.Json, out bool more);
            if (!more) return;
            if (added == 0)
            {
                merger.Note($"the {what} said more {unit} remained but returned no new ones; check the sheet for {unit} that are missing");
                return;
            }
            cache = true;
        }
    }

    // ------------------------------------------------------------------ stage 1

    private static async Task<(List<(int Page, string Name)>, List<int>)?> ChooseSheetsAsync(ToolRunContext ctx, IPdfDocument doc, CancellationToken ct)
    {
        var schedules = DoorSheetFinder.FindScheduleSheets(doc, ct);
        var used = schedules.Where(s => s.Use).Select(s => s.PageIndex).ToList();
        var plans = DoorSheetFinder.FindPlanSheets(doc, DoorSheetFinder.TagLikeWords(doc, used), schedules.Select(s => s.PageIndex).ToHashSet(), ct);
        var st = new ReviewTable
        {
            Title = "Door schedule sheets",
            Columns = ["Page", "Sheet", "Title", "Use"],
            ReadOnlyColumns = ["Page", "Sheet", "Title"],
            Rows = schedules.Select(c => new Dictionary<string, string>
            {
                ["Page"] = (c.PageIndex + 1).ToString(CultureInfo.InvariantCulture), ["Sheet"] = c.Sheet ?? "", ["Title"] = c.Title, ["Use"] = c.Use ? "Y" : "N",
            }).ToList(),
        };
        for (int i = 0; i < schedules.Count; i++)
            if (!schedules[i].Use) st.Flags[i] = schedules[i].Reason + "; set Use to Y to read it";
        var pt = new ReviewTable
        {
            Title = "Enlarged plan sheets (for handing)",
            Columns = ["Page", "Sheet", "Title", "Tags", "Use"],
            ReadOnlyColumns = ["Page", "Sheet", "Title", "Tags"],
            Rows = plans.Select(c => new Dictionary<string, string>
            {
                ["Page"] = (c.PageIndex + 1).ToString(CultureInfo.InvariantCulture), ["Sheet"] = c.Sheet ?? "", ["Title"] = c.Title,
                ["Tags"] = c.TagHits.ToString(CultureInfo.InvariantCulture), ["Use"] = c.Use ? "Y" : "N",
            }).ToList(),
        };
        for (int i = 0; i < plans.Count; i++)
            if (!plans[i].Use) pt.Flags[i] = plans[i].Reason;

        var review = await ctx.Host.ReviewAsync("Confirm the door schedule and plan sheets", [st, pt], ct);
        if (!review.Approved) return null;
        List<int> Chosen(ReviewTable? t) => t is null ? [] : t.Rows
            .Where(r => r.TryGetValue("Use", out var u) && u.Trim().StartsWith('Y'))
            .Select(r => int.TryParse(r.GetValueOrDefault("Page"), out var p) ? p - 1 : -1)
            .Where(p => p >= 0 && p < doc.PageCount).Distinct().ToList();
        var sTable = review.Tables.FirstOrDefault(t => t.Title == st.Title) ?? review.Tables[0];
        var pTable = review.Tables.FirstOrDefault(t => t.Title == pt.Title);
        var schedulePages = Chosen(sTable).Select(p => (p, doc.SheetNumber(p) is { Length: > 0 } s ? s : $"p{p + 1}")).ToList();
        var planPages = Chosen(pTable);
        ctx.Log.Gate("sheets", (schedulePages.Count == 0 ? "none" : string.Join(",", schedulePages.Select(s => s.Item2))) + $"; {planPages.Count} plan page(s)");
        if (schedulePages.Count == 0) throw new InvalidOperationException("No door schedule sheet was chosen, so there is nothing to read.");
        return (schedulePages, planPages);
    }

    // ------------------------------------------------------------------ stage 3

    private static async Task AskNamedSetsAsync(ToolRunContext ctx, DoorWorking w, CancellationToken ct)
    {
        foreach (var (named, doors) in DoorScheduleLogic.NamedSets(w))
        {
            ct.ThrowIfCancellationRequested();
            var suggested = DoorScheduleLogic.SuggestSet(w, named);
            var numbered = w.Data.Sets.Where(s => s.Set?.StartsWith('#') == true).ToList();
            string Opt(HardwareSetBlock s) => $"Map to {s.Set} ({s.Subtitle})";
            var options = new List<string>();
            if (suggested is not null) options.Add(Opt(suggested));
            options.AddRange(numbered.Where(s => s != suggested).Select(Opt));
            options.Add(KeepSeparate);
            var a = await ctx.Host.AskAsync(new Question($"named-set-{named}",
                $"Door(s) {string.Join(", ", doors)} use \"{named}\", a set named in words. Map it to a numbered set by function?",
                options), ct);
            var m = Regex.Match(a ?? "", @"Map to (#\S+)");
            if (m.Success && w.Data.Sets.Any(s => s.Set == m.Groups[1].Value))
            {
                DoorScheduleLogic.MapNamedSet(w, named, m.Groups[1].Value);
                ctx.Log.Gate($"named set {named}", "mapped to " + m.Groups[1].Value);
            }
            else
            {
                ctx.Log.Gate($"named set {named}", "kept separate");
                foreach (var d in doors) w.Flag(d, $"set \"{named}\" kept separate; it has no hardware block");
            }
        }
    }

    private static async Task AskAssembliesAsync(ToolRunContext ctx, DoorWorking w, ScopeCheck scope, CancellationToken ct)
    {
        var sep = DoorScheduleLogic.SeparateAssemblies(w, scope);
        if (sep.Count == 0) return;
        var a = await ctx.Host.AskAsync(new Question("separate-assemblies",
            "These look like separately scoped assemblies: " + string.Join("; ", sep.Select(s => $"{s.Door} ({s.Reason})")) +
            ". Include them in the schedule and flag them, or leave them out?", [IncludeFlag, Exclude]), ct);
        bool include = !a.Equals(Exclude, StringComparison.OrdinalIgnoreCase);
        ctx.Log.Gate("separate assemblies", include ? "include + flag" : "excluded");
        foreach (var (door, reason) in sep)
        {
            var d = w.Data.Doors.First(x => x.Door == door);
            if (!include) { w.Data.Doors.Remove(d); continue; }
            if (!d.Notes.Contains("SEPARATE SCOPE", StringComparison.OrdinalIgnoreCase))
                w.ReplaceDoor(d, d with { Notes = DoorScheduleLogic.Join($"SEPARATE SCOPE ASSEMBLY - {reason}", d.Notes) });
            w.Flag(door, "separately scoped assembly");
        }
    }

    private async Task<ScopeCheck> CrossCheckScopeAsync(ToolRunContext ctx, DoorWorking w, ScopedRun? scoped, CancellationToken ct)
    {
        ctx.Inputs.TryGetValue(InputScope, out var scopePath);
        if (scoped is not null && !ScopeNeedsReading(scopePath))
        {
            // the confirmed scope already says which openings and sets are Edge's: compare locally, no Claude call
            var local = LocalScopeCheck(w, scoped.Scope);
            ctx.Log.Gate("scope", $"checked locally against the confirmed scope ({local.Mismatches.Count} mismatches); doors.cross-check-scope not called");
            return local;
        }
        if (!ctx.Inputs.TryGetValue(InputScope, out var path) || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            ctx.Log.Gate("scope", "no scope input; only the sheet tallies are checked");
            return ScopeCheck.Empty;
        }
        ctx.Log.Input(path);
        ctx.Host.Progress("Reading Edge's scope lines and checking the counts...", 0.42);
        ctx.Progress.Working("Reading Edge's scope lines");
        var (images, text) = await LoadScopeAsync(ctx, path, ct);
        if (images.Count == 0 && text.Length == 0)
        {
            ctx.Log.Warning("scope input had no door / frame / hardware lines; the scope check was skipped");
            return ScopeCheck.Empty;
        }
        var summary = JsonSerializer.Serialize(DoorScheduleLogic.ScheduleSummary(w), new JsonSerializerOptions { WriteIndented = false });
        var res = DoorPrompts.ParseScope((await AskAsync(ctx, DoorPrompts.CrossCheckScope(images, text, summary, _prompts), ct)).Json);
        foreach (var n in res.Notes) ctx.Log.Warning("scope note: " + n);
        ctx.Log.Gate("scope", $"{res.ScopeLines.Count} scope lines, {res.Mismatches.Count} mismatches, {res.AddedScope.Count} added-scope items");
        return res;
    }

    [GeneratedRegex(@"\b(DOORS?|FRAMES?|HARDWARE|HDW|HINGES?|LOCKS?|LOCKSETS?|LEVERS?|LATCH(ES)?|THUMB ?TURNS?|DEADBOLTS?|STOPS?|GASKET\w*|THRESHOLDS?|CLOSERS?|PRE-?HUNG|SLABS?|OPENINGS?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DoorLineRx();

    [GeneratedRegex(@"\b(CABINET|CASEWORK|DRAWER|VANITY|MILLWORK)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CaseworkRx();

    /// <summary>Scope as images (screenshot / PDF pages) and text (narrative door, frame and hardware lines only).</summary>
    private async Task<(List<(byte[] Png, string Label)>, string)> LoadScopeAsync(ToolRunContext ctx, string path, CancellationToken ct)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var images = new List<(byte[], string)>();
        var text = "";
        switch (ext)
        {
            case ".png":
                images.Add((await File.ReadAllBytesAsync(path, ct), "Edge scope lines"));
                break;
            case ".jpg" or ".jpeg":
                images.Add((await ToPngAsync(await File.ReadAllBytesAsync(path, ct)), "Edge scope lines"));
                break;
            case ".pdf":
                using (var sd = pdf.Open(path))
                {
                    var sb = new System.Text.StringBuilder();
                    for (int p = 0; p < Math.Min(4, sd.PageCount); p++)
                    {
                        images.Add((await sd.RenderPngAsync(p, 1600, null, ct), $"Edge scope page {p + 1}"));
                        sb.AppendLine(FinishSheetFinder.TextIn(sd, p));
                    }
                    text = string.Join("\n", sb.ToString().Split('\n').Where(l => DoorLineRx().IsMatch(l) && !CaseworkRx().IsMatch(l)));
                }
                break;
            default: // narrative workbook, through NarrativeLoader only (columns mapped by title; pricing is never read)
                try
                {
                    var n = await NarrativeLoader.LoadAsync(ctx, excel, path, claude, _prompts, ct);
                    text = string.Join("\n", n.WorkOrders.SelectMany(wo => wo.Lines)
                        .Where(l => DoorLineRx().IsMatch(l.Description) && !CaseworkRx().IsMatch(l.Description))
                        .Select(l => $"{l.DwgNo} | {l.Description} | {l.ScopeCode} | {l.UnitOfMeasure} | {l.QuantityText}"));
                }
                catch (Exception e) when (e is NarrativeLayoutException or IOException or InvalidDataException or KeyNotFoundException)
                {
                    ctx.Log.Warning("narrative scope skipped: " + e.Message);
                }
                break;
        }
        return (images, text);
    }

    private static async Task<byte[]> ToPngAsync(byte[] image)
    {
        using var src = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(src.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(image);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        src.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(src);
        using var bitmap = await decoder.GetSoftwareBitmapAsync();
        using var dest = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, dest);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();
        var bytes = new byte[dest.Size];
        using var input = dest.GetInputStreamAt(0);
        using var reader = new DataReader(input);
        await reader.LoadAsync((uint)dest.Size);
        reader.ReadBytes(bytes);
        return bytes;
    }

    // ------------------------------------------------------------------ stage 4

    private async Task ReadHandingAsync(ToolRunContext ctx, IPdfDocument doc, DoorWorking w, IReadOnlyList<int> planPages, CancellationToken ct)
    {
        var need = w.Data.Doors.Where(d => !DoorScheduleLogic.IsHanding(d.Handing)).ToList();
        var hits = DoorSheetFinder.FindTags(doc, planPages, need.Select(d => d.Door));
        var first = hits.GroupBy(h => h.Door, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var found = need.Where(d => first.ContainsKey(d.Door)).ToList();
        ctx.Host.Progress($"Handing: {found.Count} of {need.Count} door tags found on {planPages.Count} plan page(s).", 0.5);
        int read = 0;
        for (int b = 0; b < found.Count; b += HandingBatch)
        {
            ct.ThrowIfCancellationRequested();
            var batch = found.Skip(b).Take(HandingBatch).ToList();
            var crops = new List<(byte[] Png, string Label)>();
            foreach (var d in batch)
            {
                var h = first[d.Door];
                var region = DoorSheetFinder.CropAround(h.Box, doc.PageSize(h.PageIndex), CropPt);
                crops.Add((await doc.RenderPngAsync(h.PageIndex, CropPx, region, ct),
                    $"door {d.Door}{(d.Slabs > 1 ? " (pair)" : "")} | {d.Location} | unit {d.Unit} | sheet {h.Sheet ?? $"p{h.PageIndex + 1}"}"));
            }
            ctx.Host.Progress($"Reading handing ({Math.Min(b + HandingBatch, found.Count)} of {found.Count})...", 0.5 + 0.2 * b / Math.Max(1, found.Count));
            ctx.Progress.Report("Reading door handing from the plans", b, found.Count);
            var res = DoorPrompts.ParseHanding((await AskAsync(ctx,
                DoorPrompts.ReadHanding(crops, batch.Select(d => (d.Door, d.Location, DoorScheduleLogic.SecureSide(d.Location))).ToList(), _prompts), ct)).Json);
            foreach (var r in res.Doors)
            {
                var d = w.Data.Doors.FirstOrDefault(x => x.Door.Equals(r.Door.Trim(), StringComparison.OrdinalIgnoreCase));
                if (d is null || !DoorScheduleLogic.IsHanding(r.Handing)) continue;
                var handing = DoorScheduleLogic.NormalizeHanding(r.Handing);
                bool pair = handing.Contains('/');
                if (pair != d.Slabs > 1) w.Flag(d.Door, $"handing \"{handing}\" doesn't match {d.Slabs} leaf/leaves");
                var note = r.Note.Trim();
                var keep = note.Length > 0 && !note.Contains("not found", StringComparison.OrdinalIgnoreCase) ? char.ToUpperInvariant(note[0]) + note[1..] : null;
                w.ReplaceDoor(d, d with { Handing = handing, Notes = keep is null ? d.Notes : DoorScheduleLogic.Join(d.Notes, keep) });
                if (r.Confidence < DoorScheduleLogic.LowConfidence) w.Flag(d.Door, $"handing read with low confidence ({r.Confidence:0.00})");
                read++;
            }
        }
        if (found.Count > 0) ctx.Progress.Report("Read door handing from the plans", found.Count, found.Count);
        var inferred = DoorScheduleLogic.InferStacked(w);
        ctx.Log.Gate("handing read", $"{read} read from the plans, {inferred.Count} inferred from stacks");
    }
}
