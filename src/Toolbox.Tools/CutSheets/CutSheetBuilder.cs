using System.Text;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Tools.Prompts;

namespace Toolbox.Tools.CutSheets;

public sealed class CutSheetBuilderOptions
{
    /// <summary>Library root (AppSettings.CutSheetLibrary), read each run so a settings change applies at once.</summary>
    public required Func<string> LibraryRoot { get; init; }
    public Func<DateTime> Clock { get; init; } = () => DateTime.Now;
    public PromptRegistry Prompts { get; init; } = PromptRegistry.Default;
}

public enum CutSheetSource { Library, Download, AiGen, Skip }

/// <summary>What the builder plans for one item (shown at the review gate).</summary>
public sealed class CutSheetPlan
{
    public required CutSheetItem Item { get; init; }
    public CutSheetSource Source { get; set; } = CutSheetSource.Skip;
    public LibraryEntry? Entry { get; set; }
    /// <summary>Downloaded PDF in the work folder (Download only, until it is saved to the library).</summary>
    public string? DownloadTemp { get; set; }
    public AiSpec? Ai { get; set; }
    public string Pages { get; set; } = "";
    public string Highlight { get; set; } = "";
    public string Detail { get; set; } = "";
    public List<string> Notes { get; } = [];
}

/// <summary>
/// Cut sheets for the Finish &amp; Hardware Package (spec 5.1 stage 6), ported from the cut-sheet-finder skill:
/// library first (fuzzy maker/model search, MFR before AI), then a manufacturer PDF found by Claude with web
/// search and checked by <see cref="CutSheetDownloader"/>, then an AI GEN sheet. A review gate lists every item's
/// planned source with Pages and Highlight editable; nothing is written before approval. Then: new library
/// entries (additive, archived on replace), one submittal sheet per item in the "6 Materials &amp; Hardware"
/// subfolders, the two combined submittals and "Cut Sheet Items.csv", all through ctx.Writer.
/// </summary>
public sealed class CutSheetBuilder : ICutSheetBuilder
{
    public const string ToolId = "cutsheets";
    public const string GateName = "cutsheets.review";
    public const string ItemsCsvName = "Cut Sheet Items.csv";
    public static readonly IReadOnlyList<string> ItemsCsvColumns =
        ["Tag", "Folder", "Category", "Title", "Mfr", "Model", "Finish", "LibraryKey", "FileName", "Pages", "Highlight", "Notes"];

    private readonly IClaudeClient _claude;
    private readonly IPdfService _pdf;
    private readonly CutSheetDownloader _downloader;
    private readonly CutSheetRenderer _renderer;
    private readonly CutSheetBuilderOptions _options;

    public CutSheetBuilder(IClaudeClient claude, IPdfService pdf, IOcrService? ocr, HttpClient http, CutSheetBuilderOptions options)
        : this(claude, pdf, new CutSheetDownloader(http, pdf, ocr), new CutSheetRenderer(pdf, ocr), options) { }

    public CutSheetBuilder(IClaudeClient claude, IPdfService pdf, CutSheetDownloader downloader, CutSheetRenderer renderer, CutSheetBuilderOptions options)
    {
        _claude = claude;
        _pdf = pdf;
        _downloader = downloader;
        _renderer = renderer;
        _options = options;
    }

    public async Task<CutSheetRunResult> BuildAsync(ToolRunContext ctx, IReadOnlyList<CutSheetItem> items, string projectName, CancellationToken ct = default)
    {
        var project = string.IsNullOrWhiteSpace(projectName) ? "TEST" : projectName.Trim();
        var root = _options.LibraryRoot();
        CheckLibraryRoot(root);
        ctx.Host.Progress("Reading the cut sheet library");
        var lib = CutSheetLibrary.Load(root);
        var mhRoot = ctx.Project.PathOf(FolderStandard.MaterialsHardware);
        var prior = ReadPriorItems(Path.Combine(mhRoot, ItemsCsvName));
        var work = Path.Combine(ctx.WorkFolder, "cutsheets");
        Directory.CreateDirectory(work);

        // ---------------- 1. plan every item ----------------
        var plans = new List<CutSheetPlan>();
        for (int i = 0; i < items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var it = items[i];
            ctx.Host.Progress($"Finding a cut sheet for {it.Tag}", items.Count == 0 ? null : 0.6 * i / items.Count);
            ctx.Progress.Report($"Finding a cut sheet for {it.Tag}", i, items.Count);
            plans.Add(await PlanAsync(ctx, it, lib, prior.GetValueOrDefault(it.Tag), work, ct).ConfigureAwait(false));
        }

        // ---------------- 2. review gate ----------------
        var table = GateTable(plans);
        var review = await ctx.Host.ReviewAsync(GateName, [table], ct).ConfigureAwait(false);
        if (!review.Approved)
        {
            ctx.Log.Gate(GateName, "cancelled");
            return new CutSheetRunResult([], [], [], [], plans.Select(p => $"{p.Item.Tag}: run cancelled at review").ToList());
        }
        var edited = review.Tables.FirstOrDefault(t => t.Title == table.Title) ?? table;
        int changes = await ApplyEditsAsync(ctx, plans, edited, ct).ConfigureAwait(false);
        ctx.Log.Gate(GateName, changes == 0 ? "approved" : $"approved with {changes} edit(s)");

        // ---------------- 3. library: additive ----------------
        var outputs = new List<WriteResult>();
        await SaveToLibraryAsync(ctx, lib, plans, outputs, ct).ConfigureAwait(false);

        // ---------------- 4. sheets ----------------
        var logo = lib.LogoFile();
        var built = new List<(CutSheetPlan Plan, string Path)>();
        var buildable = plans.Where(p => p.Source != CutSheetSource.Skip).ToList();
        for (int i = 0; i < buildable.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var p = buildable[i];
            ctx.Host.Progress($"Building the {p.Item.Tag} sheet", 0.6 + 0.3 * i / Math.Max(1, buildable.Count));
            ctx.Progress.Report($"Building the {p.Item.Tag} cut sheet", i, buildable.Count);
            try
            {
                var r = await BuildSheetAsync(ctx, lib, p, project, logo, work, ct).ConfigureAwait(false);
                outputs.Add(r);
                ctx.Log.Output(r);
                built.Add((p, r.TargetPath));
            }
            catch (Exception e) when (e is not OperationCanceledException and not SafeWriteException)
            {
                p.Notes.Add("sheet not built: " + e.Message);
                ctx.Log.Warning($"{p.Item.Tag}: sheet not built ({e.GetType().Name})");
                p.Source = CutSheetSource.Skip;
            }
        }

        // ---------------- 5. combined submittals + item list ----------------
        ctx.Host.Progress("Combining the submittals", 0.92);
        ctx.Progress.Working("Combining the submittals");
        foreach (var (name, isMat) in new[] { ("Materials", true), ("Hardware", false) })
        {
            var set = built.Where(b => CutSheetCategories.IsMaterial(b.Plan.Item.Category) == isMat)
                           .OrderBy(b => CutSheetCategories.NaturalKey(b.Plan.Item.Tag), StringComparer.Ordinal)
                           .Select(b => b.Path).ToList();
            if (set.Count == 0) continue;
            var temp = Path.Combine(work, $"combined-{name}-{Guid.NewGuid():N}.pdf");
            await _pdf.MergeAsync(set, temp, ct).ConfigureAwait(false);
            var r = await ctx.Writer.CommitAsync(temp, Path.Combine(mhRoot, CombinedName(project, name)), ct).ConfigureAwait(false);
            outputs.Add(r);
            ctx.Log.Output(r);
        }
        var csv = await ctx.Writer.WriteAllBytesAsync(Path.Combine(mhRoot, ItemsCsvName), Csv.ToBytes(ItemsCsv(plans)), ct).ConfigureAwait(false);
        outputs.Add(csv);
        ctx.Log.Output(csv);

        var result = new CutSheetRunResult(
            outputs,
            plans.Where(p => p.Source == CutSheetSource.Library).Select(p => p.Item.Tag).ToList(),
            plans.Where(p => p.Source == CutSheetSource.Download).Select(p => p.Item.Tag).ToList(),
            plans.Where(p => p.Source == CutSheetSource.AiGen).Select(p => p.Item.Tag).ToList(),
            plans.Where(p => p.Source == CutSheetSource.Skip).Select(p => $"{p.Item.Tag}: {SkipReason(p)}").ToList());
        foreach (var s in result.Skipped) ctx.Log.Warning("skipped " + s);
        ctx.Host.Progress($"Cut sheets: {result.FromLibrary.Count} from the library, {result.Downloaded.Count} downloaded, " +
                          $"{result.AiGenerated.Count} AI GEN, {result.Skipped.Count} skipped", 1.0);
        return result;
    }

    public static string CombinedName(string project, string set) => $"{CutSheetCategories.SafeFileName(project.ToUpperInvariant())} - {set} Submittal.pdf";

    public static string OutputPath(IProjectContext project, CutSheetItem item) =>
        Path.Combine(project.PathOf(CutSheetCategories.FolderKey(item.Category)),
            CutSheetCategories.SafeFileName(string.IsNullOrWhiteSpace(item.EntryName) ? $"{item.Tag} {item.Title}" : item.EntryName) + ".pdf");

    private static void CheckLibraryRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException("The cut sheet library folder isn't set (Settings).");
        var drive = Path.GetPathRoot(Path.GetFullPath(root));
        if (string.IsNullOrEmpty(drive) || !Directory.Exists(drive))
            throw new InvalidOperationException($"The cut sheet library \"{root}\" can't be reached (is the {drive} drive connected?).");
    }

    // ======================= planning =======================

    private async Task<CutSheetPlan> PlanAsync(ToolRunContext ctx, CutSheetItem it, CutSheetLibrary lib,
        IReadOnlyDictionary<string, string>? prior, string work, CancellationToken ct)
    {
        var plan = new CutSheetPlan { Item = it };
        if (CutSheetCategories.IsPleaseSpecify(it))
        {
            plan.Source = CutSheetSource.Skip;
            plan.Detail = "PLEASE SPECIFY item";
            return plan;
        }

        // the user's earlier choice (Cut Sheet Items.csv) wins when its key is still in the library
        LibraryEntry? hit = prior is not null ? lib.Find(prior.GetValueOrDefault("LibraryKey")) : null;
        if (hit is not null)
        {
            plan.Pages = prior!.GetValueOrDefault("Pages") ?? "";
            plan.Highlight = prior!.GetValueOrDefault("Highlight") ?? "";
        }
        hit ??= lib.BestMatch(it.Mfr, it.Model, it.Title)?.Entry;
        if (hit is not null)
        {
            plan.Source = CutSheetSource.Library;
            plan.Entry = hit;
            plan.Detail = hit.IsAi ? "library AI GEN sheet" : "library";
            if (!hit.IsAi) return await DefaultPagesAsync(plan, lib.FullPath(hit), ct).ConfigureAwait(false);
        }

        // web search: items with no entry, or only an AI entry (a manufacturer PDF replaces it)
        if (!IsGeneric(it))
        {
            try
            {
                var res = await AskAsync(ctx, CutSheetPrompts.FindManufacturerPdf(it, _options.Prompts), ct).ConfigureAwait(false);
                var cands = CutSheetPrompts.ParseCandidates(res.Json).Candidates
                    .OrderByDescending(c => c.IsManufacturer).ThenByDescending(c => c.Confidence).ToList();
                var (ok, attempts) = await _downloader.TryCandidatesAsync(cands.Select(c => c.Url), it.Model, work, ct).ConfigureAwait(false);
                if (ok is not null)
                {
                    plan.Source = CutSheetSource.Download;
                    plan.DownloadTemp = ok.TempPath;
                    plan.Entry = NewEntry(lib, it, ai: false, ok.Url, ok.Pages);
                    lib.Entries.Add(plan.Entry); // later tags for the same product reuse it
                    plan.Detail = ok.Url;
                    plan.Pages = "";
                    plan.Highlight = "";
                    return plan;
                }
                if (attempts.Count > 0) plan.Notes.Add("downloads refused: " + string.Join("; ", attempts.Select(a => a.Reason)));
                else if (cands.Count == 0) plan.Notes.Add("no manufacturer PDF found online");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                plan.Notes.Add("online search failed: " + e.Message);
                ctx.Log.Warning($"{it.Tag}: online search failed ({e.GetType().Name})");
            }
        }
        if (hit is not null) return plan; // keep the existing AI sheet

        return await PlanAiAsync(ctx, plan, lib, ct).ConfigureAwait(false);
    }

    private async Task<CutSheetPlan> PlanAiAsync(ToolRunContext ctx, CutSheetPlan plan, CutSheetLibrary lib, CancellationToken ct)
    {
        try
        {
            var res = await AskAsync(ctx, CutSheetPrompts.AiSpecSheet(plan.Item, _options.Prompts), ct).ConfigureAwait(false);
            plan.Ai = AiSpec.Parse(res.Json);
            plan.Source = CutSheetSource.AiGen;
            plan.Entry = NewEntry(lib, plan.Item, ai: true, "", 1);
            lib.Entries.Add(plan.Entry);
            plan.Detail = "AI GEN summary";
            plan.Pages = "";
            plan.Highlight = "";
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            plan.Source = CutSheetSource.Skip;
            plan.Detail = "no sheet found; AI GEN failed: " + e.Message;
            ctx.Log.Warning($"{plan.Item.Tag}: AI GEN failed ({e.GetType().Name})");
        }
        return plan;
    }

    /// <summary>A library PDF longer than 2 pages: keep only the pages that name the model (the user can edit).</summary>
    private async Task<CutSheetPlan> DefaultPagesAsync(CutSheetPlan plan, string pdfPath, CancellationToken ct)
    {
        if (plan.Pages.Length > 0 || !File.Exists(pdfPath)) return plan;
        try
        {
            using var doc = _pdf.Open(pdfPath);
            if (doc.PageCount <= 2) return plan;
            var keep = new List<int>();
            for (int p = 0; p < doc.PageCount; p++)
                if (await _downloader.ModelOnPageAsync(doc, p, plan.Item.Model, ct).ConfigureAwait(false) is true) keep.Add(p + 1);
            if (keep.Count > 0) plan.Pages = string.Join(",", keep);
            plan.Notes.Add($"library PDF has {doc.PageCount} pages: check Pages");
        }
        catch (Exception e) when (e is not OperationCanceledException) { plan.Notes.Add("library PDF unreadable: " + e.Message); }
        return plan;
    }

    private static bool IsGeneric(CutSheetItem it) =>
        string.IsNullOrWhiteSpace(it.Model) &&
        (string.IsNullOrWhiteSpace(it.Mfr) || it.Mfr.Contains("EDGE CONSTRUCTION", StringComparison.OrdinalIgnoreCase));

    private static LibraryEntry NewEntry(CutSheetLibrary lib, CutSheetItem it, bool ai, string url, int pages)
    {
        var cat = CutSheetLibrary.LibraryCategory(it.Category);
        var key = lib.UniqueKey(CutSheetLibrary.KeyStem(it.Mfr, it.Model, ai));
        return new LibraryEntry
        {
            Key = key,
            Type = ai ? "AI" : "MFR",
            Manufacturer = it.Mfr.ToUpperInvariant(),
            Model = it.Model,
            Description = it.Title.ToUpperInvariant(),
            Category = cat,
            File = ai ? $@"AI\{key}.json" : $@"PDFs\{cat}\{key}.pdf",
            SourceUrl = url,
            Pages = pages.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Added = CutSheetLibrary.Today(),
            Notes = ai ? "AI generated - replace with manufacturer PDF when found" : "",
        };
    }

    private async Task<ClaudeResult> AskAsync(ToolRunContext ctx, ClaudeRequest req, CancellationToken ct)
    {
        var r = await _claude.AskLoggedAsync(ctx.Log, req, ct).ConfigureAwait(false);
        return r;
    }

    // ======================= review gate =======================

    public const string ColSource = "Source", ColPages = "Pages", ColHighlight = "Highlight";

    public static string SourceLabel(CutSheetSource s) => s switch
    {
        CutSheetSource.Library => "Library",
        CutSheetSource.Download => "Download",
        CutSheetSource.AiGen => "AI GEN",
        _ => "Skip",
    };

    public static ReviewTable GateTable(IReadOnlyList<CutSheetPlan> plans)
    {
        var rows = new List<Dictionary<string, string>>();
        var flags = new Dictionary<int, string>();
        for (int i = 0; i < plans.Count; i++)
        {
            var p = plans[i];
            rows.Add(new Dictionary<string, string>
            {
                ["Tag"] = p.Item.Tag,
                ["Title"] = p.Item.Title,
                ["Mfr"] = p.Item.Mfr,
                ["Model"] = p.Item.Model,
                [ColSource] = SourceLabel(p.Source),
                ["Key"] = p.Entry?.Key ?? "",
                [ColPages] = p.Pages,
                [ColHighlight] = p.Highlight,
                ["Detail"] = string.Join(" | ", new[] { p.Detail }.Concat(p.Notes).Where(s => s.Length > 0)),
            });
            if (p.Source == CutSheetSource.Skip) flags[i] = "No cut sheet: " + SkipReason(p);
            else if (p.Source == CutSheetSource.AiGen) flags[i] = "AI GEN sheet (no manufacturer PDF found)";
            else if (p.Notes.Count > 0) flags[i] = string.Join("; ", p.Notes);
        }
        return new ReviewTable
        {
            Title = "Cut sheets",
            Columns = ["Tag", "Title", "Mfr", "Model", ColSource, "Key", ColPages, ColHighlight, "Detail"],
            Rows = rows,
            Flags = flags,
            ReadOnlyColumns = ["Tag", "Title", "Mfr", "Model", "Key", "Detail"],
        };
    }

    /// <summary>Source may be changed to Skip (or AI GEN); Pages and Highlight are taken as typed.</summary>
    private async Task<int> ApplyEditsAsync(ToolRunContext ctx, List<CutSheetPlan> plans, ReviewTable edited, CancellationToken ct)
    {
        int changes = 0;
        var byTag = edited.Rows.GroupBy(r => r.GetValueOrDefault("Tag") ?? "", StringComparer.OrdinalIgnoreCase)
                               .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        CutSheetLibrary? lib = null;
        foreach (var p in plans)
        {
            if (!byTag.TryGetValue(p.Item.Tag, out var row)) continue;
            var src = (row.GetValueOrDefault(ColSource) ?? "").Trim();
            if (src.Equals("Skip", StringComparison.OrdinalIgnoreCase) && p.Source != CutSheetSource.Skip)
            {
                p.Source = CutSheetSource.Skip;
                p.Detail = "skipped at review";
                changes++;
                continue;
            }
            if (src.Replace(" ", "").Equals("AIGEN", StringComparison.OrdinalIgnoreCase) && p.Source != CutSheetSource.AiGen)
            {
                lib ??= CutSheetLibrary.Load(_options.LibraryRoot());
                p.Notes.Add("AI GEN chosen at review");
                await PlanAiAsync(ctx, p, lib, ct).ConfigureAwait(false);
                changes++;
                continue;
            }
            var pages = (row.GetValueOrDefault(ColPages) ?? "").Trim();
            var hl = (row.GetValueOrDefault(ColHighlight) ?? "").Trim();
            if (pages != p.Pages) { p.Pages = pages; changes++; }
            if (hl != p.Highlight) { p.Highlight = hl; changes++; }
        }
        return changes;
    }

    private static string SkipReason(CutSheetPlan p) =>
        string.Join("; ", new[] { p.Detail }.Concat(p.Notes).Where(s => s.Length > 0).DefaultIfEmpty("no source"));

    // ======================= writes =======================

    private async Task SaveToLibraryAsync(ToolRunContext ctx, CutSheetLibrary lib, List<CutSheetPlan> plans, List<WriteResult> outputs, CancellationToken ct)
    {
        var added = new List<LibraryEntry>();
        foreach (var p in plans)
        {
            if (p.Entry is null) continue;
            byte[]? data = p.Source switch
            {
                CutSheetSource.Download when p.DownloadTemp is not null => await File.ReadAllBytesAsync(p.DownloadTemp, ct).ConfigureAwait(false),
                CutSheetSource.AiGen when p.Ai is not null => Encoding.UTF8.GetBytes(p.Ai.ToJson()),
                _ => null,
            };
            if (data is null) continue;
            ctx.Host.Progress($"Adding {p.Entry.Key} to the library");
            var w = await lib.WriteFileAsync(ctx.Writer, p.Entry.File, data, ct).ConfigureAwait(false);
            outputs.Add(w);
            ctx.Log.Output(w);
            added.Add(p.Entry);
        }
        if (await CutSheetLibrary.SaveEntriesAsync(lib.Root, added, ctx.Writer, ct).ConfigureAwait(false) is { } idx)
        {
            outputs.Add(idx);
            ctx.Log.Output(idx);
        }
        foreach (var e in added)
        {
            var i = lib.Entries.FindIndex(x => string.Equals(x.Key, e.Key, StringComparison.OrdinalIgnoreCase));
            if (i >= 0) lib.Entries[i] = e; else lib.Entries.Add(e);
        }
    }

    private async Task<WriteResult> BuildSheetAsync(ToolRunContext ctx, CutSheetLibrary lib, CutSheetPlan p, string project, string? logo, string work, CancellationToken ct)
    {
        var it = p.Item;
        var header = new SheetHeader(it.Tag, it.Title, it.Mfr, it.Model, it.Finish, project, it.Category);
        var temp = Path.Combine(work, $"sheet-{Guid.NewGuid():N}.pdf");
        var entry = p.Entry ?? throw new InvalidOperationException("no library entry");
        if (entry.IsAi)
        {
            var spec = p.Ai ?? AiSpec.Parse(await File.ReadAllTextAsync(lib.FullPath(entry), ct).ConfigureAwait(false));
            _renderer.BuildAi(spec, header, logo, _options.Clock(), temp);
        }
        else
        {
            var source = p.DownloadTemp ?? lib.FullPath(entry);
            if (!File.Exists(source)) throw new FileNotFoundException($"library file missing: {entry.File}");
            int pageCount;
            using (var d = _pdf.Open(source)) pageCount = d.PageCount;
            var kept = PageSpec.Parse(p.Pages, pageCount);
            if (kept.Count == 0) throw new InvalidOperationException($"Pages '{p.Pages}' selects nothing (the PDF has {pageCount} pages)");
            bool multiItem = entry.Model.IndexOfAny(['/', ',', ';']) >= 0;
            var info = await _renderer.BuildManufacturerAsync(source, kept, header, HighlightSpec.Parse(p.Highlight), multiItem, logo, temp, ct).ConfigureAwait(false);
            foreach (var n in info.Notes) { p.Notes.Add(n); ctx.Log.Warning($"{it.Tag}: {n}"); }
        }
        return await ctx.Writer.CommitAsync(temp, OutputPath(ctx.Project, it), ct).ConfigureAwait(false);
    }

    /// <summary>The project's "Cut Sheet Items.csv" (skill columns), one row per item including skipped ones.</summary>
    public string ItemsCsv(IReadOnlyList<CutSheetPlan> plans) => Csv.Write(ItemsCsvColumns,
        plans.OrderBy(p => CutSheetCategories.IsMaterial(p.Item.Category) ? 0 : 1)
             .ThenBy(p => CutSheetCategories.NaturalKey(p.Item.Tag), StringComparer.Ordinal)
             .Select(p => (IReadOnlyList<string>)
             [
                 p.Item.Tag,
                 FolderName(p.Item.Category),
                 CutSheetCategories.Normalize(p.Item.Category),
                 p.Item.Title, p.Item.Mfr, p.Item.Model, p.Item.Finish,
                 p.Source == CutSheetSource.Skip ? "" : p.Entry?.Key ?? "",
                 Path.GetFileNameWithoutExtension(CutSheetCategories.SafeFileName(string.IsNullOrWhiteSpace(p.Item.EntryName) ? $"{p.Item.Tag} {p.Item.Title}" : p.Item.EntryName) + ".pdf"),
                 p.Pages, p.Highlight,
                 p.Source == CutSheetSource.Skip ? SkipReason(p) : string.Join("; ", p.Notes),
             ]));

    private static string FolderName(string category) => Path.GetFileName(FolderStandard.RelativePaths[CutSheetCategories.FolderKey(category)]);

    private static Dictionary<string, IReadOnlyDictionary<string, string>> ReadPriorItems(string path)
    {
        var map = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return map;
        try
        {
            string text;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(fs, Encoding.UTF8, true)) text = r.ReadToEnd();
            var rows = Csv.Parse(text);
            if (rows.Count == 0) return map;
            var h = rows[0];
            foreach (var row in rows.Skip(1))
            {
                var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < h.Count; i++) d[h[i].Trim()] = i < row.Count ? row[i] : "";
                if (d.TryGetValue("Tag", out var tag) && tag.Length > 0) map.TryAdd(tag, d);
            }
        }
        catch (IOException) { }
        return map;
    }
}
