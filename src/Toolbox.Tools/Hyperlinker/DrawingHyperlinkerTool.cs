using System.Diagnostics;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Pdf;
using Toolbox.Tools.WoPackages;

namespace Toolbox.Tools.Hyperlinker;

/// <summary>
/// Drawing Hyperlinker (spec 5.5). Finds detail/section bubbles, elevation markers, "SEE x/A-###" notes and
/// sheet callouts in the arch and/or shop set, and adds a highlighted box on each that jumps to the referenced
/// view (zoom to its area, not just the page), in the same PDF or across the two. The original PDF is replaced
/// through the safe writer (the old version goes to Archive\). No Claude steps.
/// </summary>
public sealed class DrawingHyperlinkerTool : ITool
{
    public const string ToolId = "drawing-hyperlinker";
    public const string InputArch = "arch";
    public const string InputShop = "shop";
    public const string GateMode = "hyperlink-mode";
    public const string GateReview = "hyperlink-review";
    public const string AnswerArch = "Arch only";
    public const string AnswerShop = "Shop only";
    public const string AnswerBoth = "Both (with cross-links)";
    /// <summary>ToolRunContext.Options key: "companion-square" (default) | "link-appearance" | "border-only".</summary>
    public const string OptionStyle = "highlight-style";
    /// <summary>ToolRunContext.Options key: max pages to OCR per set (default 60; 0 = no OCR).</summary>
    public const string OptionOcrPages = "ocr-max-pages";
    public const string DefaultStyle = "companion-square";

    public static readonly IReadOnlyList<string> ReviewColumns =
        ["Include", "File", "Page", "Sheet", "Refs found", "Linked precise", "Linked whole sheet", "Sheet callouts", "Cross-links", "Unresolved"];

    private readonly IPdfService _pdf;
    private readonly IPdfLinkWriter _links;
    private readonly IOcrService? _ocr;

    public DrawingHyperlinkerTool() : this(new PdfService(), new PdfLinkWriter()) { }

    public DrawingHyperlinkerTool(IPdfService pdf, IPdfLinkWriter links, IOcrService? ocr = null)
    {
        _pdf = pdf;
        _links = links;
        _ocr = ocr;
    }

    public ToolInfo Info { get; } = new(
        ToolId, Department.Engineering, "Packages", "Drawing Hyperlinker",
        "Adds highlighted, clickable boxes on detail/section/elevation callouts and sheet references that jump to " +
        "the exact view on the target sheet, within the arch set, the shop set, or across both. You check the counts " +
        "per sheet before anything is written; the old PDF goes to Archive.",
        "link", NeedsFullAutoCad: false,
        [
            new(InputArch, "Arch drawing set (combined PDF)", [".pdf"], FolderStandard.ArchPdfs, "*.pdf", PickLargestOrNewest: true),
            new(InputShop, "Shop drawing set (PDF, optional)", [".pdf"], FolderStandard.ShopPdf, "*.pdf", Required: false),
        ]);

    public async Task<ToolOutcome> RunAsync(ToolRunContext ctx, CancellationToken ct = default)
    {
        var host = ctx.Host;
        var clock = Stopwatch.StartNew();
        ctx.Inputs.TryGetValue(InputArch, out var archPath);
        ctx.Inputs.TryGetValue(InputShop, out var shopPath);
        bool hasArch = !string.IsNullOrWhiteSpace(archPath) && File.Exists(archPath);
        bool hasShop = !string.IsNullOrWhiteSpace(shopPath) && File.Exists(shopPath);
        if (!hasArch && !hasShop) return Fail(ctx, "Pick the arch drawing set PDF (and the shop drawing PDF, if you want it linked).");

        // 1. Which set(s)?
        string mode;
        if (hasArch && hasShop)
        {
            mode = await host.AskAsync(new Question(GateMode, "Link which set?", [AnswerArch, AnswerShop, AnswerBoth], AllowOther: false), ct).ConfigureAwait(false);
            mode = mode.StartsWith("Both", StringComparison.OrdinalIgnoreCase) ? AnswerBoth
                 : mode.StartsWith("Shop", StringComparison.OrdinalIgnoreCase) ? AnswerShop : AnswerArch;
        }
        else mode = hasArch ? AnswerArch : AnswerShop;
        ctx.Log.Gate(GateMode, mode);
        bool linkArch = mode is AnswerArch or AnswerBoth, linkShop = mode is AnswerShop or AnswerBoth;
        if (hasArch && hasShop && Path.GetFullPath(archPath!).Equals(Path.GetFullPath(shopPath!), StringComparison.OrdinalIgnoreCase))
            return Fail(ctx, "The arch set and the shop set are the same file.");

        // 2. Read the set(s): words, sheet numbers, border lines (cached by size + date).
        var docs = new List<PdfFileDocument>();
        try
        {
            var cacheFolder = CacheFolder(ctx.WorkFolder);
            var sets = new List<LinkSet>();
            var timing = new List<string>();
            int ocrMax = ctx.Options.TryGetValue(OptionOcrPages, out var o) && int.TryParse(o, out var n) ? n : 60;
            var openList = new List<(string Name, string Path, bool Source)>();
            if (hasArch && (linkArch || mode == AnswerBoth)) openList.Add(("Arch", archPath!, linkArch));
            if (hasShop && linkShop) openList.Add(("Shop", shopPath!, true));
            double share = 0.5 / openList.Count;
            for (int k = 0; k < openList.Count; k++)
            {
                var (name, path, source) = openList[k];
                ctx.Log.Input(path);
                var sw = Stopwatch.StartNew();
                var doc = _pdf is PdfService ps ? ps.OpenFile(path) : _pdf.Open(path) as PdfFileDocument ?? new PdfFileDocument(path);
                docs.Add(doc);
                int total = doc.PageCount;
                double baseF = 0.02 + share * k;
                host.Progress($"Reading {Path.GetFileName(path)} ({total} pages)...", baseF);
                bool cached = await PdfPageCache.LoadOrPrefetchAsync(doc, cacheFolder,
                    new InlineProgress(i => { if (i % 10 == 0 || i == total) host.Progress($"Reading {name} set: page {i} of {total}", baseF + share * 0.9 * i / total); }), ct).ConfigureAwait(false);
                int ocrd = await OcrScannedPagesAsync(doc, ocrMax, host, ct).ConfigureAwait(false);
                if (ocrd > 0) PdfPageCache.TrySave(doc, cacheFolder);
                var index = new SheetIndex(Enumerable.Range(0, total).Select(doc.SheetNumber).ToList());
                sets.Add(new LinkSet { Name = name, Path = doc.Path, Doc = doc, Index = index, IsSource = source });
                timing.Add($"{name}: {total} pages read in {sw.Elapsed.TotalSeconds:0.0} s{(cached ? " (from cache)" : "")}{(ocrd > 0 ? $", {ocrd} scanned page(s) OCR'd" : "")}");
            }
            if (mode == AnswerBoth)
                foreach (var s in sets) s.CrossTargets.AddRange(sets.Where(x => x != s));
            if (sets.Where(s => s.IsSource).All(s => s.Index.SheetNumbers.All(x => x is null)))
                return Fail(ctx, "No sheet numbers were found in the set(s) (scanned drawings without OCR?). Nothing was linked.");

            // 3. Find references and their target views.
            host.Progress("Finding references...", 0.55);
            var planner = new HyperlinkPlanner();
            var plan = planner.Plan(sets, null, ct);
            ctx.Log.Gate("hyperlink-found", $"{plan.Refs} refs, {plan.Links.Count} links");

            // 4. Review gate: per-sheet counts; the user can exclude sheets.
            var (tables, rowKeys) = ReviewTables(plan);
            host.Progress("Waiting for the review...", 0.65);
            var review = await host.ReviewAsync(GateReview, tables, ct).ConfigureAwait(false);
            if (!review.Approved)
            {
                ctx.Log.Gate(GateReview, "cancelled");
                return new ToolOutcome(false, "Cancelled at the review. Nothing was written.", []);
            }
            var excluded = Excluded(review.Tables.FirstOrDefault()?.Rows, rowKeys);
            var links = plan.Links.Where(l => !excluded.Contains((l.Source, l.SourcePage))).ToList();
            ctx.Log.Gate(GateReview, $"approved: {links.Count} links, {excluded.Count} sheet(s) excluded");
            if (links.Count == 0) return new ToolOutcome(false, "No links to write (none found, or every sheet was excluded). Nothing was written.", []);

            // 5. Write each linked set to a temp file, then replace the originals (old versions archived).
            var style = ctx.Options.TryGetValue(OptionStyle, out var st) && !string.IsNullOrWhiteSpace(st) ? st.Trim() : DefaultStyle;
            var writer = _links is PdfLinkWriter pw
                ? new PdfLinkWriter { Style = pw.Style, FillOpacity = pw.FillOpacity, BorderWidth = pw.BorderWidth, Author = pw.Author, RemoveExisting = true }
                : _links;
            var jobs = new List<(LinkSet Set, string Temp, int Count)>();
            var bySet = links.GroupBy(l => l.Source).ToList();
            for (int i = 0; i < bySet.Count; i++)
            {
                var g = bySet[i];
                var srcDir = Path.GetDirectoryName(g.Key.Path)!;
                var specs = g.Select(l => new LinkSpec(l.SourcePage, l.SourceBox, l.TargetPage, l.TargetArea,
                    l.IsCross ? Path.GetRelativePath(srcDir, l.Target.Path) : null, Tooltip: l.Tooltip, HighlightStyle: style)).ToList();
                var temp = Path.Combine(ctx.WorkFolder, $"linked-{i}-{Path.GetFileName(g.Key.Path)}");
                host.Progress($"Writing {specs.Count} links into {Path.GetFileName(g.Key.Path)}...", 0.7 + 0.2 * i / bySet.Count);
                await writer.WriteAsync(g.Key.Path, temp, specs, ct).ConfigureAwait(false);
                jobs.Add((g.Key, temp, specs.Count));
            }
            foreach (var d in docs) d.Dispose();
            docs.Clear();

            var outputs = new List<WriteResult>();
            foreach (var (set, temp, _) in jobs)
            {
                try { outputs.Add(await ctx.Writer.CommitAsync(temp, set.Path, ct).ConfigureAwait(false)); }
                catch (SafeWriteException ex)
                {
                    ctx.Log.Warning($"Could not replace {Path.GetFileName(set.Path)}: {ex.Message}");
                    return new ToolOutcome(false,
                        $"{Path.GetFileName(set.Path)} could not be replaced ({ex.Message}). Close it in Bluebeam (or wait for Egnyte) and run again. " +
                        $"Nothing was overwritten." + (outputs.Count > 0 ? $" {outputs.Count} other file(s) were already replaced." : ""), outputs);
                }
            }
            foreach (var r in outputs) ctx.Log.Output(r);

            // 6. Summary.
            int precise = links.Count(l => l.Precision == LinkPrecision.Precise);
            int wholeSheet = links.Count(l => l.Precision == LinkPrecision.WholeSheet);
            int sheetLinks = links.Count(l => l.Precision == LinkPrecision.Sheet);
            int cross = links.Count(l => l.IsCross);
            int unresolved = plan.Unresolved.Count(u => !excluded.Contains((u.Set, u.Page)));
            var summary =
                $"Linked {string.Join(" and ", jobs.Select(j => $"{Path.GetFileName(j.Set.Path)} ({j.Count} links)"))}. " +
                $"{plan.Refs} references found; {precise} links zoom to the view, {wholeSheet} open the whole sheet (view not found), " +
                $"{sheetLinks} are sheet callouts; {unresolved} unresolved (sheet not in the set). " +
                (excluded.Count > 0 ? $"{excluded.Count} sheet(s) excluded. " : "") +
                (cross > 0 ? $"{cross} cross-links between the arch and shop PDFs: they only work while both files keep their names and stay in the same folders. " : "") +
                $"The old version(s) were moved to Archive. Time: {clock.Elapsed.TotalSeconds:0} s ({string.Join("; ", timing)}).";
            host.Progress("Done.", 1.0);
            return new ToolOutcome(true, summary, outputs);
        }
        finally
        {
            foreach (var d in docs) d.Dispose();
        }
    }

    /// <summary>Index cache folder: next to the run folders in the Toolbox workspace (never in the project).</summary>
    public static string CacheFolder(string workFolder) =>
        Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workFolder))) ?? workFolder, "_pdf-index-cache");

    /// <summary>OCR for pages with (almost) no text, up to <paramref name="max"/> pages. Returns how many were read.</summary>
    private async Task<int> OcrScannedPagesAsync(PdfFileDocument doc, int max, IToolHost host, CancellationToken ct)
    {
        if (_ocr is null || max <= 0) return 0;
        var scanned = Enumerable.Range(0, doc.PageCount).Where(p => doc.SizedWords(p).Count < 10).Take(max).ToList();
        int n = 0;
        foreach (var p in scanned)
        {
            ct.ThrowIfCancellationRequested();
            host.Progress($"OCR of scanned page {p + 1} ({n + 1} of {scanned.Count})...");
            try
            {
                var (w, _) = doc.PageSize(p);
                int px = (int)Math.Min(12000, Math.Max(2000, w * 3.5));
                var png = await doc.RenderPngAsync(p, px, null, ct).ConfigureAwait(false);
                var words = await _ocr.ReadAsync(png, p, px / w, ct).ConfigureAwait(false);
                if (words.Count == 0) continue;
                doc.ReplaceWords(p, words.Select(x => new SizedWord(x.Text, x.Box, x.Box.H)).ToList());
                n++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // No OCR language, render failure, etc.: the page stays unlinked.
                return n;
            }
        }
        return n;
    }

    private static (List<ReviewTable> Tables, List<(LinkSet, int)> Keys) ReviewTables(LinkPlan plan)
    {
        var rows = new List<Dictionary<string, string>>();
        var keys = new List<(LinkSet, int)>();
        var flags = new Dictionary<int, string>();
        foreach (var s in plan.Pages.Where(p => p.Refs > 0))
        {
            if (s.Unresolved > 0 || s.WholeSheet > s.Precise) flags[rows.Count] = s.Unresolved > 0 ? $"{s.Unresolved} unresolved" : "most links open the whole sheet";
            rows.Add(new()
            {
                ["Include"] = "Yes",
                ["File"] = s.Set.Name,
                ["Page"] = (s.Page + 1).ToString(),
                ["Sheet"] = s.Sheet,
                ["Refs found"] = s.Refs.ToString(),
                ["Linked precise"] = s.Precise.ToString(),
                ["Linked whole sheet"] = s.WholeSheet.ToString(),
                ["Sheet callouts"] = s.SheetLinks.ToString(),
                ["Cross-links"] = s.Cross.ToString(),
                ["Unresolved"] = s.Unresolved.ToString(),
            });
            keys.Add((s.Set, s.Page));
        }
        var t1 = new ReviewTable
        {
            Title = "Links per sheet (set Include to No to leave a sheet alone)",
            Columns = ReviewColumns,
            Rows = rows,
            Flags = flags,
            ReadOnlyColumns = ReviewColumns.Where(c => c != "Include").ToList(),
        };
        var urows = plan.Unresolved.Take(500).Select(u => new Dictionary<string, string>
        {
            ["File"] = u.Set.Name,
            ["Page"] = (u.Page + 1).ToString(),
            ["Sheet"] = u.Set.Index.SheetNumbers[u.Page] ?? "",
            ["Reference"] = u.Ref.Text,
        }).ToList();
        var t2 = new ReviewTable
        {
            Title = $"Unresolved references ({plan.Unresolved.Count}): the sheet is not in the set",
            Columns = ["File", "Page", "Sheet", "Reference"],
            Rows = urows,
            ReadOnlyColumns = ["File", "Page", "Sheet", "Reference"],
        };
        return ([t1, t2], keys);
    }

    private static HashSet<(LinkSet, int)> Excluded(List<Dictionary<string, string>>? rows, List<(LinkSet, int)> keys)
    {
        var set = new HashSet<(LinkSet, int)>();
        if (rows is null) return set;
        // Matched by file + page (the grid may be sorted, and rows may be added or removed).
        var byKey = keys.ToDictionary(k => $"{k.Item1.Name}|{k.Item2 + 1}", k => k, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<(LinkSet, int)>();
        foreach (var r in rows)
        {
            if (!byKey.TryGetValue($"{r.GetValueOrDefault("File", "").Trim()}|{r.GetValueOrDefault("Page", "").Trim()}", out var key)) continue;
            seen.Add(key);
            var inc = r.GetValueOrDefault("Include", "Yes").Trim();
            if (inc.StartsWith("N", StringComparison.OrdinalIgnoreCase) || inc == "0" || inc.Equals("false", StringComparison.OrdinalIgnoreCase))
                set.Add(key);
        }
        foreach (var k in keys) if (!seen.Contains(k)) set.Add(k); // a deleted row = excluded
        return set;
    }

    private static ToolOutcome Fail(ToolRunContext ctx, string message)
    {
        ctx.Log.Warning(message);
        return new ToolOutcome(false, message, []);
    }

    private sealed class InlineProgress(Action<int> report) : IProgress<int>
    {
        private readonly object _gate = new();
        public void Report(int value) { lock (_gate) report(value); }
    }
}
