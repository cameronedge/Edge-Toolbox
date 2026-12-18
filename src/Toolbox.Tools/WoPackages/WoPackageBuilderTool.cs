using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Excel;
using Toolbox.Documents.Pdf;
using Toolbox.Tools.Narrative;

namespace Toolbox.Tools.WoPackages;

/// <summary>
/// WO Package Builder (spec 5.4). For each work order: a scope cover page from the narrative (quantities,
/// no pricing) followed by only the arch pages its references point to, saved as
/// Drafting\0 Architecturals\WO Packages\&lt;WO&gt; - &lt;description&gt;.pdf. No Claude steps.
/// </summary>
public sealed class WoPackageBuilderTool : ITool
{
    public const string ToolId = "wo-package-builder";
    public const string InputNarrative = "narrative";
    public const string InputArch = "arch";
    public const string GateBuilderOnly = "wo-builder-only";
    public const string GatePages = "wo-pages";

    private readonly IExcelService _excel;
    private readonly IPdfService _pdf;
    private readonly Func<DateTime> _clock;
    private readonly IClaudeClient? _claude; // only for the narrative header fallback (titles, never values)

    public WoPackageBuilderTool() : this(new ExcelService(), new PdfService()) { }

    public WoPackageBuilderTool(IExcelService excel, IPdfService pdf, Func<DateTime>? clock = null, IClaudeClient? claude = null)
    {
        _excel = excel;
        _pdf = pdf;
        _clock = clock ?? (() => DateTime.Now);
        _claude = claude;
    }

    public ToolInfo Info { get; } = new(
        ToolId, Department.Engineering, "Packages", "WO Package Builder",
        "Builds one PDF per work order: a scope cover page from the narrative (with quantities, no pricing) " +
        "followed by only the arch pages that work order references. You check the page list before anything is written.",
        "package", NeedsFullAutoCad: false,
        [
            new(InputNarrative, "Scope narrative", [".xlsx", ".xlsm"], FolderStandard.Narratives, "*Narrative*.xls*"),
            new(InputArch, "Arch drawings", [".pdf"], FolderStandard.ArchPdfs, "*.pdf", PickLargestOrNewest: true),
        ]);

    public async Task<ToolOutcome> RunAsync(ToolRunContext ctx, CancellationToken ct = default)
    {
        var host = ctx.Host;
        if (!ctx.Inputs.TryGetValue(InputNarrative, out var narrPath) || !File.Exists(narrPath))
            return Fail(ctx, "Pick the scope narrative workbook (8 Narratives).");
        if (!ctx.Inputs.TryGetValue(InputArch, out var archPath) || !File.Exists(archPath))
            return Fail(ctx, "Pick the combined arch drawing set PDF.");
        ctx.Log.Input(narrPath);
        ctx.Log.Input(archPath);

        // 1. Narrative (columns mapped by title, pricing guard first; no pricing is ever read).
        host.Progress("Reading the narrative...", 0.02);
        ctx.Progress.Working("Reading the narrative");
        NarrativeReadResult narr;
        try { narr = await NarrativeLoader.LoadAsync(ctx, _excel, narrPath, _claude, null, ct).ConfigureAwait(false); }
        catch (NarrativeLayoutException ex) { return Fail(ctx, $"The narrative was not read: {ex.Message}"); }
        if (narr.Warnings.Count > 0) ctx.Log.Warning($"Narrative: {narr.Warnings.Count} warning(s).");
        if (narr.WorkOrders.Count == 0 && narr.BuilderList.Count == 0) return Fail(ctx, "The narrative has no work orders.");

        // 2. Sheet index of the arch set.
        using var doc = _pdf.Open(archPath);
        host.Progress($"Reading sheet numbers on {doc.PageCount} pages of {Path.GetFileName(archPath)}...", 0.05);
        if (doc is PdfFileDocument f)
        {
            int total = doc.PageCount;
            ctx.Progress.Report("Reading sheet numbers in the arch set", 0, total);
            await f.PrefetchAsync(0, new InlineProgress(n =>
            {
                ctx.Progress.Report("Reading sheet numbers in the arch set", n, total);
                if (n % 10 == 0 || n == total) host.Progress($"Reading sheet numbers: page {n} of {total}", 0.05 + 0.55 * n / total);
            }), ct).ConfigureAwait(false);
        }
        else ctx.Progress.Working("Reading sheet numbers in the arch set");
        var index = await SheetIndex.BuildAsync(doc, ct).ConfigureAwait(false);
        int numbered = index.SheetNumbers.Count(s => s is not null);
        if (numbered == 0) return Fail(ctx, "No sheet numbers were found in the arch set (scanned drawings?). Pick a vector PDF set.");

        // 3. Plans: narrative WOs, then builder-only WOs (F-01..F-05) if the user wants them.
        var plans = narr.WorkOrders.Select(w => WoPlanner.Plan(w, index)).ToList();
        var narrNos = new HashSet<string>(narr.WorkOrders.Select(w => w.DwgNo), StringComparer.OrdinalIgnoreCase);
        var builderOnly = narr.BuilderList.Where(b => !narrNos.Contains(b.DwgNo))
                                          .GroupBy(b => b.DwgNo, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        if (builderOnly.Count > 0)
        {
            var names = string.Join(", ", builderOnly.Select(b => $"{b.DwgNo} \"{b.Description}\""));
            var answer = await host.AskAsync(new Question(GateBuilderOnly,
                $"{builderOnly.Count} work order(s) are in 'Drafting WO Builder' but have no narrative lines: {names}. " +
                "Build them from the description alone (for example \"Level 1 FP\" -> the level 1 floor plan sheet)?",
                [AnswerBuild, AnswerSkip], AllowOther: false), ct).ConfigureAwait(false);
            bool build = answer.StartsWith("Build", StringComparison.OrdinalIgnoreCase);
            ctx.Log.Gate(GateBuilderOnly, build ? "build" : "skip");
            var extra = builderOnly.Select(b => WoPlanner.PlanFromDescription(b, index)).ToList();
            if (!build) foreach (var p in extra) { p.Include = false; p.Notes.Add("skipped (no narrative lines)"); }
            plans.AddRange(extra);
        }
        plans = OrderLikeBuilder(plans, narr.BuilderList);

        // 4. Review gate: one row per WO, sheet list editable.
        var (rows, flags) = WoPlanner.ToRows(plans);
        var table = new ReviewTable
        {
            Title = $"WO packages ({Path.GetFileName(archPath)})",
            Columns = WoPlanner.Columns,
            Rows = rows,
            Flags = flags,
            ReadOnlyColumns = WoPlanner.ReadOnlyColumns,
        };
        host.Progress("Waiting for the page list review...", 0.62);
        var review = await host.ReviewAsync(GatePages, [table], ct).ConfigureAwait(false);
        if (!review.Approved)
        {
            ctx.Log.Gate(GatePages, "cancelled");
            return new ToolOutcome(false, "Cancelled at the page list review. Nothing was written.", []);
        }
        var approvedRows = review.Tables.FirstOrDefault()?.Rows ?? [];
        var final = WoPlanner.FromReview(plans, approvedRows, index);
        var toBuild = final.Where(p => p.Include && p.Sheets.Count > 0).ToList();
        var noPages = final.Where(p => p.Include && p.Sheets.Count == 0).ToList();
        int excluded = final.Count(p => !p.Include) + (plans.Count - final.Count);
        ctx.Log.Gate(GatePages, $"approved: {toBuild.Count} to build, {excluded} excluded, {noPages.Count} without pages");
        if (toBuild.Count == 0)
        {
            return new ToolOutcome(false, "No work orders to build (none included, or none has pages).", []);
        }

        // 5. Covers + packages, assembled in the work folder, then committed through the safe writer.
        var folder = ctx.Project.PathOf(FolderStandard.WoPackages);
        ctx.Writer.EnsureFolder(folder);
        var project = ctx.Project.Name;
        var date = _clock();
        var archName = Path.GetFileName(archPath);
        var jobs = new List<(WoPlan Plan, string Temp, string Target)>();
        var assemblies = new List<PdfAssembly>();
        for (int i = 0; i < toBuild.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var p = toBuild[i];
            host.Progress($"Cover page {p.DwgNo}", 0.65 + 0.05 * i / toBuild.Count);
            ctx.Progress.Report($"Making the cover page for {p.DwgNo}", i, toBuild.Count);
            var cover = Path.Combine(ctx.WorkFolder, $"cover-{i:000}.pdf");
            WoCoverPage.Save(new WoCoverData(project, date, archName, p), cover);
            var temp = Path.Combine(ctx.WorkFolder, $"package-{i:000}.pdf");
            var name = WoPlanner.SafeFileName($"{p.DwgNo} - {p.Description}") + ".pdf";
            jobs.Add((p, temp, Path.Combine(folder, name)));
            assemblies.Add(new PdfAssembly(temp,
                [new PdfPart(cover), new PdfPart(archPath, p.Sheets.Select(s => s.SourcePage).ToList())],
                $"{p.DwgNo} - {p.Description}"));
        }
        host.Progress("Extracting arch pages...", 0.72);
        ctx.Progress.Report("Building the WO packages", 0, assemblies.Count);
        await AssembleAsync(assemblies, n =>
        {
            ctx.Progress.Report("Building the WO packages", n, assemblies.Count);
            host.Progress($"Built {n} of {assemblies.Count} packages", 0.72 + 0.2 * n / assemblies.Count);
        }, ct).ConfigureAwait(false);
        ctx.Progress.Working("Saving the packages to the project");

        var outputs = new List<WriteResult>();
        var dupNames = jobs.GroupBy(j => j.Target, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        foreach (var d in dupNames) ctx.Log.Warning($"Two work orders map to the same file name: {Path.GetFileName(d)}; the later one archives the earlier.");
        foreach (var (p, temp, target) in jobs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var res = await ctx.Writer.CommitAsync(temp, target, ct).ConfigureAwait(false);
                outputs.Add(res);
            }
            catch (SafeWriteException ex)
            {
                ctx.Log.Warning($"Stopped: could not save {Path.GetFileName(target)} ({ex.Message}).");
                return new ToolOutcome(false,
                    $"Stopped after {outputs.Count} of {jobs.Count} packages: {Path.GetFileName(target)} could not be saved " +
                    $"({ex.Message}). Close it in Bluebeam (or wait for Egnyte) and run again. Nothing was overwritten.", outputs);
            }
        }

        int unresolvedWos = toBuild.Count(p => p.Unresolved.Count > 0);
        int unresolvedRefs = toBuild.Sum(p => p.Unresolved.Count);
        int fully = toBuild.Count - unresolvedWos;
        int archived = outputs.Count(o => o.ArchivedTo is not null);
        var summary =
            $"Built {outputs.Count} WO package(s) in {FolderStandard.RelativePaths[FolderStandard.WoPackages]}: " +
            $"{fully} fully resolved, {unresolvedWos} with unresolved references ({unresolvedRefs} refs" +
            (unresolvedWos > 0 ? ": " + string.Join(", ", toBuild.Where(p => p.Unresolved.Count > 0).Select(p => p.DwgNo)) : "") + "). " +
            $"Skipped {excluded} (not included)" + (noPages.Count > 0 ? $" and {noPages.Count} with no pages ({string.Join(", ", noPages.Select(p => p.DwgNo))})" : "") + "." +
            (archived > 0 ? $" {archived} earlier version(s) moved to Archive." : "");
        host.Progress("Done.", 1.0);
        return new ToolOutcome(true, summary, outputs);
    }

    public const string AnswerBuild = "Build them from the description";
    public const string AnswerSkip = "Skip them";

    private async Task AssembleAsync(IReadOnlyList<PdfAssembly> list, Action<int> progress, CancellationToken ct)
    {
        if (_pdf is PdfService ps)
        {
            await ps.AssembleAsync(list, new InlineProgress(progress), ct).ConfigureAwait(false);
            return;
        }
        // Any other IPdfService: extract, then merge (opens the source once per package).
        int n = 0;
        foreach (var a in list)
        {
            var parts = new List<string>();
            foreach (var part in a.Parts)
            {
                if (part.Pages is null) { parts.Add(part.Source); continue; }
                var t = a.DestTemp + $".part{parts.Count}.pdf";
                await _pdf.ExtractPagesAsync(part.Source, part.Pages, t, ct).ConfigureAwait(false);
                parts.Add(t);
            }
            await _pdf.MergeAsync(parts, a.DestTemp, ct).ConfigureAwait(false);
            progress(++n);
        }
    }

    /// <summary>Builder list order (F-01.., A-01..), then any WO the builder does not list, in narrative order.</summary>
    private static List<WoPlan> OrderLikeBuilder(List<WoPlan> plans, IReadOnlyList<WoBuilderEntry> builder)
    {
        var pos = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < builder.Count; i++) pos.TryAdd(builder[i].DwgNo, i);
        return plans.Select((p, i) => (p, i))
                    .OrderBy(x => pos.TryGetValue(x.p.DwgNo, out var k) ? k : builder.Count + x.i)
                    .Select(x => x.p).ToList();
    }

    private static ToolOutcome Fail(ToolRunContext ctx, string message)
    {
        ctx.Log.Warning(message);
        return new ToolOutcome(false, message, []);
    }

    /// <summary>Synchronous IProgress (System.Progress posts to the UI context and can arrive late or out of order).</summary>
    private sealed class InlineProgress(Action<int> report) : IProgress<int>
    {
        private readonly object _gate = new();
        public void Report(int value) { lock (_gate) report(value); }
    }
}
