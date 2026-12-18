using System.Diagnostics;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Pdf;
using Toolbox.Tools.WoPackages;

namespace Toolbox.Tools.Hyperlinker;

/// <summary>
/// Drawing Hyperlinker (spec 5.5, as changed by the admin): writes a NEW COPY of the shop drawings,
/// "&lt;shop name&gt; - LINKED.pdf" next to the shop PDF, with highlighted, clickable boxes on the shop drawings'
/// references: into the arch set ("2/A09.02", "Arch Ref: A10.00", zoomed to the view or schedule) and within the
/// shop set. The shop PDF and the arch PDF are only read, never written. A previous LINKED copy goes to Archive\.
/// No Claude steps.
/// </summary>
public sealed class DrawingHyperlinkerTool : ITool
{
    public const string ToolId = "drawing-hyperlinker";
    public const string InputShop = "shop";
    public const string InputArch = "arch";
    public const string GateReview = "hyperlink-review";
    /// <summary>Added to the shop file name for the linked copy.</summary>
    public const string LinkedSuffix = " - LINKED";
    /// <summary>ToolRunContext.Options key: "companion-square" (default) | "link-appearance" | "border-only".</summary>
    public const string OptionStyle = "highlight-style";
    /// <summary>ToolRunContext.Options key: max pages to OCR per set (default 60; 0 = no OCR).</summary>
    public const string OptionOcrPages = "ocr-max-pages";
    public const string DefaultStyle = "companion-square";

    public static readonly IReadOnlyList<string> ReviewColumns =
        ["Include", "Page", "Sheet", "Refs found", "Linked precise", "Linked whole sheet", "Unresolved"];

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
        "Makes a linked copy of the shop drawings (\"- LINKED.pdf\", next to the shop PDF): every arch reference on the " +
        "shop sheets becomes a highlighted box that opens the arch set zoomed to that view or schedule, and shop sheet " +
        "references jump within the copy. You check the counts per sheet before anything is written. The shop and arch " +
        "PDFs are not changed.",
        "link", NeedsFullAutoCad: false,
        [
            new(InputShop, "Shop drawings", [".pdf"], FolderStandard.ShopPdf, "*.pdf"),
            new(InputArch, "Arch drawings", [".pdf"], FolderStandard.ArchPdfs, "*.pdf", PickLargestOrNewest: true),
        ]);

    /// <summary>"Units (U).pdf" -> "Units (U) - LINKED.pdf" in the same folder (a LINKED copy picked as the input maps to itself).</summary>
    public static string OutputPathFor(string shopPath)
    {
        var name = Path.GetFileNameWithoutExtension(shopPath);
        if (name.EndsWith(LinkedSuffix, StringComparison.OrdinalIgnoreCase)) name = name[..^LinkedSuffix.Length];
        return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(shopPath))!, name + LinkedSuffix + ".pdf");
    }

    public async Task<ToolOutcome> RunAsync(ToolRunContext ctx, CancellationToken ct = default)
    {
        var host = ctx.Host;
        var clock = Stopwatch.StartNew();
        ctx.Inputs.TryGetValue(InputShop, out var shopPath);
        ctx.Inputs.TryGetValue(InputArch, out var archPath);
        if (string.IsNullOrWhiteSpace(shopPath) || !File.Exists(shopPath)) return Fail(ctx, "Pick the shop drawing PDF.");
        if (string.IsNullOrWhiteSpace(archPath) || !File.Exists(archPath)) return Fail(ctx, "Pick the arch drawing set PDF.");
        if (Path.GetFullPath(archPath).Equals(Path.GetFullPath(shopPath), StringComparison.OrdinalIgnoreCase))
            return Fail(ctx, "The shop drawings and the arch set are the same file.");
        var outPath = OutputPathFor(shopPath);
        if (outPath.Equals(Path.GetFullPath(archPath), StringComparison.OrdinalIgnoreCase))
            return Fail(ctx, "The linked copy would replace the arch set. Rename one of the files.");

        // 1. Read both sets: words, sheet numbers, border lines (cached by size + date). Read only.
        var docs = new List<PdfFileDocument>();
        try
        {
            var cacheFolder = CacheFolder(ctx.WorkFolder);
            var timing = new List<string>();
            int ocrMax = ctx.Options.TryGetValue(OptionOcrPages, out var o) && int.TryParse(o, out var n) ? n : 60;
            async Task<LinkSet> Open(string name, string path, bool source, double baseF)
            {
                ctx.Log.Input(path);
                var sw = Stopwatch.StartNew();
                var doc = _pdf is PdfService ps ? ps.OpenFile(path) : _pdf.Open(path) as PdfFileDocument ?? new PdfFileDocument(path);
                docs.Add(doc);
                int total = doc.PageCount;
                host.Progress($"Reading {Path.GetFileName(path)} ({total} pages)...", baseF);
                ctx.Progress.Report($"Reading the {name.ToLowerInvariant()} drawing pages", 0, total);
                bool cached = await PdfPageCache.LoadOrPrefetchAsync(doc, cacheFolder,
                    new InlineProgress(i =>
                    {
                        ctx.Progress.Report($"Reading the {name.ToLowerInvariant()} drawing pages", i, total);
                        if (i % 10 == 0 || i == total) host.Progress($"Reading {name}: page {i} of {total}", baseF + 0.25 * 0.9 * i / total);
                    }), ct).ConfigureAwait(false);
                int ocrd = await OcrScannedPagesAsync(doc, ocrMax, host, ctx.Progress, ct).ConfigureAwait(false);
                if (ocrd > 0) PdfPageCache.TrySave(doc, cacheFolder);
                timing.Add($"{name}: {total} pages read in {sw.Elapsed.TotalSeconds:0.0} s{(cached ? " (from cache)" : "")}{(ocrd > 0 ? $", {ocrd} scanned page(s) OCR'd" : "")}");
                return new LinkSet
                {
                    Name = name, Path = doc.Path, Doc = doc, IsSource = source,
                    Index = new SheetIndex(Enumerable.Range(0, total).Select(doc.SheetNumber).ToList()),
                };
            }
            var shop = await Open("Shop", shopPath, true, 0.02).ConfigureAwait(false);
            var arch = await Open("Arch", archPath, false, 0.28).ConfigureAwait(false);
            shop.CrossTargets.Add(arch);
            if (arch.Index.SheetNumbers.All(x => x is null))
                return Fail(ctx, "No sheet numbers were found in the arch set (scanned drawings without OCR?). Nothing was linked.");
            if (shop.Index.SheetNumbers.All(x => x is null) && shop.Doc.PageCount > 0 && Enumerable.Range(0, shop.Doc.PageCount).All(p => shop.Doc.SizedWords(p).Count == 0))
                return Fail(ctx, "The shop drawings have no text (scanned without OCR?). Nothing was linked.");

            // 2. Find the references on the shop sheets and their targets.
            host.Progress("Finding references...", 0.55);
            ctx.Progress.Working("Finding references on the shop sheets");
            var planner = new HyperlinkPlanner();
            var plan = planner.Plan([shop, arch], null, ct);
            ctx.Log.Gate("hyperlink-found", $"{plan.Refs} refs, {plan.Links.Count} links");

            // 3. Review gate: per shop sheet counts; the user can exclude sheets.
            var (tables, rowKeys) = ReviewTables(plan);
            host.Progress("Waiting for the review...", 0.65);
            var review = await host.ReviewAsync(GateReview, tables, ct).ConfigureAwait(false);
            if (!review.Approved)
            {
                ctx.Log.Gate(GateReview, "cancelled");
                return new ToolOutcome(false, "Cancelled at the review. Nothing was written.", []);
            }
            var excluded = Excluded(review.Tables.FirstOrDefault()?.Rows, rowKeys);
            var links = plan.Links.Where(l => !excluded.Contains(l.SourcePage)).ToList();
            ctx.Log.Gate(GateReview, $"approved: {links.Count} links, {excluded.Count} sheet(s) excluded");
            if (links.Count == 0) return new ToolOutcome(false, "No links to write (none found, or every sheet was excluded). Nothing was written.", []);

            // 4. Write the linked copy to the work folder, then commit it next to the shop PDF (an older copy is archived).
            var style = ctx.Options.TryGetValue(OptionStyle, out var st) && !string.IsNullOrWhiteSpace(st) ? st.Trim() : DefaultStyle;
            var writer = _links is PdfLinkWriter pw
                ? new PdfLinkWriter { Style = pw.Style, FillOpacity = pw.FillOpacity, BorderWidth = pw.BorderWidth, Author = pw.Author, RemoveExisting = true }
                : _links;
            var outDir = Path.GetDirectoryName(outPath)!;
            var specs = links.Select(l => new LinkSpec(l.SourcePage, l.SourceBox, l.TargetPage, l.TargetArea,
                l.IsCross ? Path.GetRelativePath(outDir, l.Target.Path) : null, Tooltip: l.Tooltip, HighlightStyle: style)).ToList();
            var temp = Path.Combine(ctx.WorkFolder, "linked-" + Path.GetFileName(outPath));
            host.Progress($"Writing {specs.Count} links into {Path.GetFileName(outPath)}...", 0.7);
            ctx.Progress.Working($"Writing {specs.Count} links into {Path.GetFileName(outPath)}");
            // The copy sits in the shop PDF's folder, so the relative paths are the same from either file.
            await writer.WriteAsync(shop.Path, temp, specs, ct).ConfigureAwait(false);
            foreach (var d in docs) d.Dispose();
            docs.Clear();

            WriteResult output;
            try { output = await ctx.Writer.CommitAsync(temp, outPath, ct).ConfigureAwait(false); }
            catch (SafeWriteException ex)
            {
                ctx.Log.Warning($"Could not write {Path.GetFileName(outPath)}: {ex.Message}");
                return new ToolOutcome(false,
                    $"{Path.GetFileName(outPath)} could not be written ({ex.Message}). If the older linked copy is open in Bluebeam, close it and run again. Nothing was overwritten.", []);
            }
            ctx.Log.Output(output);

            // 5. Summary.
            int precise = links.Count(l => l.Precision == LinkPrecision.Precise);
            int byDetail = links.Count(l => l.Via == "detail"), byTitle = links.Count(l => l.Via == "title"), toSchedule = links.Count(l => l.Via == "schedule");
            int wholeSheet = links.Count(l => l.Precision != LinkPrecision.Precise);
            int toArch = links.Count(l => l.IsCross);
            int unresolved = plan.Unresolved.Count(u => !excluded.Contains(u.Page));
            var archName = Path.GetFileName(archPath);
            var summary =
                $"Wrote {Path.GetFileName(outPath)} with {links.Count} links ({toArch} to the arch set, {links.Count - toArch} within the shop drawings). " +
                $"{plan.Refs} references found; {precise} links zoom to the view ({byDetail} by detail number, {byTitle} by view title, {toSchedule} to a schedule), " +
                $"{wholeSheet} open the whole sheet; {unresolved} unresolved (sheet not found). " +
                (excluded.Count > 0 ? $"{excluded.Count} sheet(s) excluded. " : "") +
                $"The links to the arch set work while {Path.GetFileName(outPath)} and {archName} keep their names and stay in their folders. " +
                $"The shop and arch PDFs were not changed." + (output.ArchivedTo is not null ? " The previous linked copy was moved to Archive." : "") +
                $" Time: {clock.Elapsed.TotalSeconds:0} s ({string.Join("; ", timing)}).";
            host.Progress("Done.", 1.0);
            return new ToolOutcome(true, summary, [output]);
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
    private async Task<int> OcrScannedPagesAsync(PdfFileDocument doc, int max, IToolHost host, IStepProgress progress, CancellationToken ct)
    {
        if (_ocr is null || max <= 0) return 0;
        var scanned = Enumerable.Range(0, doc.PageCount).Where(p => doc.SizedWords(p).Count < 10).Take(max).ToList();
        int n = 0, tried = 0;
        foreach (var p in scanned)
        {
            ct.ThrowIfCancellationRequested();
            host.Progress($"OCR of scanned page {p + 1} ({n + 1} of {scanned.Count})...");
            progress.Report("Reading scanned pages with OCR", tried++, scanned.Count);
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

    private static (List<ReviewTable> Tables, List<int> Keys) ReviewTables(LinkPlan plan)
    {
        var rows = new List<Dictionary<string, string>>();
        var keys = new List<int>();
        var flags = new Dictionary<int, string>();
        foreach (var s in plan.Pages.Where(p => p.Refs > 0))
        {
            int whole = s.WholeSheet + s.SheetLinks;
            if (s.Unresolved > 0 || whole > s.Precise) flags[rows.Count] = s.Unresolved > 0 ? $"{s.Unresolved} unresolved" : "most links open the whole sheet";
            rows.Add(new()
            {
                ["Include"] = "Yes",
                ["Page"] = (s.Page + 1).ToString(),
                ["Sheet"] = s.Sheet,
                ["Refs found"] = s.Refs.ToString(),
                ["Linked precise"] = s.Precise.ToString(),
                ["Linked whole sheet"] = whole.ToString(),
                ["Unresolved"] = s.Unresolved.ToString(),
            });
            keys.Add(s.Page);
        }
        var t1 = new ReviewTable
        {
            Title = "Links per shop sheet (set Include to No to leave a sheet without links)",
            Columns = ReviewColumns,
            Rows = rows,
            Flags = flags,
            ReadOnlyColumns = ReviewColumns.Where(c => c != "Include").ToList(),
        };
        var urows = plan.Unresolved.Take(500).Select(u => new Dictionary<string, string>
        {
            ["Page"] = (u.Page + 1).ToString(),
            ["Sheet"] = u.Set.Index.SheetNumbers[u.Page] ?? "",
            ["Reference"] = u.Ref.Text,
        }).ToList();
        var t2 = new ReviewTable
        {
            Title = $"Unresolved references ({plan.Unresolved.Count}): the sheet is not in the shop or arch set",
            Columns = ["Page", "Sheet", "Reference"],
            Rows = urows,
            ReadOnlyColumns = ["Page", "Sheet", "Reference"],
        };
        return ([t1, t2], keys);
    }

    private static HashSet<int> Excluded(List<Dictionary<string, string>>? rows, List<int> keys)
    {
        var set = new HashSet<int>();
        if (rows is null) return set;
        // Matched by page number (the grid may be sorted, and rows may be added or removed).
        var seen = new HashSet<int>();
        foreach (var r in rows)
        {
            if (!int.TryParse(r.GetValueOrDefault("Page", "").Trim(), out var pg) || !keys.Contains(pg - 1)) continue;
            seen.Add(pg - 1);
            var inc = r.GetValueOrDefault("Include", "Yes").Trim();
            if (inc.StartsWith("N", StringComparison.OrdinalIgnoreCase) || inc == "0" || inc.Equals("false", StringComparison.OrdinalIgnoreCase))
                set.Add(pg - 1);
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
