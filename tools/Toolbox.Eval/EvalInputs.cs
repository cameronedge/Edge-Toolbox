using System.Text.Json;
using System.Text.RegularExpressions;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Excel;
using Toolbox.Documents.Pdf;
using Toolbox.Tools;
using Toolbox.Tools.CutSheets;
using Toolbox.Tools.DoorSchedule;
using Toolbox.Tools.Materials;
using Toolbox.Tools.ShopReview;

namespace Toolbox.Eval;

/// <summary>A fixture, reference or prompt that is missing or does not load: the step cannot be evaluated.</summary>
public sealed class EvalSetupException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Where the fixtures live (read only; nothing is ever written under them except the out folder).</summary>
public sealed class EvalFixtures(string root)
{
    public string Root { get; } = root;
    public string Wacc => Path.Combine(Root, "WACC");
    public string WaccTakeoffPdf => Path.Combine(Wacc, @"Drafting\0 Architecturals\PDFs\WACC_Amenity_Millwork_Takeoff_12-08-2026.pdf");
    public string WaccFinishDwgs => Path.Combine(Wacc, @"Drafting\1 Shop CAD Files\_Assets\Finishes");
    public string WaccHardwareDwgs => Path.Combine(Wacc, @"Drafting\1 Shop CAD Files\_Assets\Hardware");
    public string GoldenHotel => Path.Combine(Root, "GoldenHotel");
    public string GhArchPdf => Path.Combine(GoldenHotel, @"Drafting\0 Architecturals\PDFs\05_The Golden Hotel - Guestrooms Drawings (90_ CDs).pdf");
    public string GhGoldenJson => Path.Combine(GoldenHotel, @"DoorSchedule\golden-hotel.json");
    public string GhShopPdf => Path.Combine(GoldenHotel, @"Drafting\2 Shop PDF Files\Archive\Golden Hotel Units (U).pdf");

    public static string Need(string path) =>
        File.Exists(path) || Directory.Exists(path) ? path : throw new EvalSetupException($"Missing fixture: {path}");

    /// <summary>Tags of the entry DWGs the team actually scheduled (same rule as the live tests).</summary>
    public static List<string> TagsOf(string folder) =>
        Directory.GetFiles(Need(folder), "*.dwg").Select(Path.GetFileNameWithoutExtension)
            .Where(n => !n!.StartsWith('_')).Select(n => n!.Split(' ')[0].ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal).ToList();
}

/// <summary>Context shared by the steps of one eval run: fixtures, the out folder, and the baseline answers.</summary>
public sealed class EvalContext(EvalFixtures fixtures, string outDir, Action<string>? log = null)
{
    private readonly Dictionary<string, object> _baseline = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, object> _shared = [];

    public EvalFixtures Fixtures { get; } = fixtures;
    public string OutDir { get; } = outDir;
    public Action<string> Log { get; } = log ?? (_ => { });
    /// <summary>True while the plan is built from dry-run answers.</summary>
    public bool Planning { get; set; }

    public object? Baseline(string stepId) => Planning ? null : _baseline.GetValueOrDefault(stepId);
    public void SetBaseline(string stepId, object output) => _baseline[stepId] = output;

    /// <summary>One instance per run of a shared input set (renders happen once for every step that uses them).</summary>
    public T Shared<T>() where T : class, new()
    {
        lock (_shared)
        {
            if (!_shared.TryGetValue(typeof(T), out var v)) _shared[typeof(T)] = v = new T();
            return (T)v;
        }
    }
}

public static class Norm
{
    public static string Key(string? s) => Regex.Replace((s ?? "").ToUpperInvariant(), @"\s+", "");
    public static string Letters(string? s) => Regex.Replace((s ?? "").ToLowerInvariant(), "[^a-z]", "");
}

// =====================================================================================================
// WACC: the finish schedule sheets and the takeoff scope pages, rendered exactly as the Finish & Hardware Package does.
// =====================================================================================================

public sealed class WaccMaterialsInputs
{
    private Task? _ready;
    public List<(string Name, IReadOnlyList<(byte[] Png, string Label)> Tiles)> Sheets { get; } = [];
    public List<(byte[] Png, string Label)> ScopeImages { get; } = [];
    public string ScopeText { get; private set; } = "";
    public List<string> ReferenceTags { get; } = [];

    public Task EnsureAsync(EvalContext ctx, CancellationToken ct) { lock (this) return _ready ??= LoadAsync(ctx, ct); }

    private async Task LoadAsync(EvalContext ctx, CancellationToken ct)
    {
        var f = ctx.Fixtures;
        ReferenceTags.AddRange(EvalFixtures.TagsOf(f.WaccFinishDwgs).Concat(EvalFixtures.TagsOf(f.WaccHardwareDwgs)).Distinct());
        if (ReferenceTags.Count == 0) throw new EvalSetupException("WACC reference: no entry DWGs found.");
        using var doc = new PdfService().Open(EvalFixtures.Need(f.WaccTakeoffPdf));
        var chosen = FinishSheetFinder.FindScheduleSheets(doc, ct).Where(c => c.Use)
            .Select(c => (Page: c.PageIndex, Name: c.Sheet is { Length: > 0 } s ? s : $"p{c.PageIndex + 1}")).ToList();
        if (chosen.Count == 0) throw new EvalSetupException("WACC takeoff: no finish schedule sheet found.");
        foreach (var (page, name) in chosen)
            Sheets.Add((name, await ScheduleTiler.RenderTilesAsync(doc, page, name, ScheduleTiler.AreaFor(doc, page, ScheduleArea.Finish), ct)));

        // Same inputs as FinishHardwarePackageTool.ReadScopeAsync.
        var text = new System.Text.StringBuilder();
        foreach (var p in FinishSheetFinder.FindTakeoffSummaryPages(doc))
        {
            ScopeImages.Add((await doc.RenderPngAsync(p, 1600, null, ct), $"takeoff page {p + 1}"));
            text.AppendLine($"--- takeoff page {p + 1} ---").AppendLine(FinishSheetFinder.TextIn(doc, p));
        }
        foreach (var (page, name) in chosen)
        {
            if (FinishSheetFinder.TakeoffKeyRegion(doc, page) is not { } key) continue;
            ScopeImages.Add((await doc.RenderPngAsync(page, 900, key, ct), $"sheet {name} EDGE TAKEOFF KEY"));
            text.AppendLine($"--- sheet {name} TAKEOFF KEY ---").AppendLine(FinishSheetFinder.TextIn(doc, page, key));
        }
        ScopeText = text.ToString();
        if (ScopeImages.Count == 0) throw new EvalSetupException("WACC takeoff: no takeoff scope pages found.");
    }
}

// =====================================================================================================
// Golden Hotel: door schedule sheet tiles, handing crops and the golden-hotel.json reference.
// =====================================================================================================

public sealed record GoldenDoor(string Door, string Unit, string Location, string Width, string Height, string Handing, string Hw, int Slabs);
public sealed record GoldenSet(string Set, int Items, int TotalQty);

public sealed partial class GhDoorInputs
{
    /// <summary>Doors sampled for the handing comparison (2 batches of 8), to keep its cost down.</summary>
    public const int HandingSample = 16;

    private Task? _ready;
    public List<(string Name, string Text, IReadOnlyList<(byte[] Png, string Label)>? DoorTiles, IReadOnlyList<(byte[] Png, string Label)>? SetTiles, bool DenseDoors, bool DenseSets)> Sheets { get; } = [];
    public List<GoldenDoor> Doors { get; } = [];
    public List<GoldenSet> Sets { get; } = [];
    public List<(GoldenDoor Door, byte[] Png, string Label)> HandingCrops { get; } = [];

    public Task EnsureAsync(EvalContext ctx, CancellationToken ct) { lock (this) return _ready ??= LoadAsync(ctx, ct); }

    private async Task LoadAsync(EvalContext ctx, CancellationToken ct)
    {
        var f = ctx.Fixtures;
        LoadGolden(File.ReadAllText(EvalFixtures.Need(f.GhGoldenJson)));
        using var doc = new PdfService().Open(EvalFixtures.Need(f.GhArchPdf));
        await doc.PrefetchAsync(ct);
        var schedules = DoorSheetFinder.FindScheduleSheets(doc, ct);
        var used = schedules.Where(s => s.Use).Select(s => s.PageIndex).ToList();
        if (used.Count == 0) throw new EvalSetupException("Golden Hotel: no door schedule sheet found.");
        foreach (var page in used)
        {
            var name = doc.SheetNumber(page) is { Length: > 0 } s ? s : $"p{page + 1}";
            var text = FinishSheetFinder.TextIn(doc, page);
            if (text.Length > 40000) text = text[..40000];
            bool hasDoors = Regex.IsMatch(text, @"DOOR\s+SCHEDULE", RegexOptions.IgnoreCase) || !Regex.IsMatch(text, @"HARDWARE\s+SET", RegexOptions.IgnoreCase);
            bool hasSets = SetHeadingRx().IsMatch(text);
            // each schedule is tiled on its own area of the sheet, as the tool does; the vector text stays the whole sheet
            var doorTiles = hasDoors ? await ScheduleTiler.RenderTilesAsync(doc, page, name, ScheduleTiler.AreaFor(doc, page, ScheduleArea.Doors), ct) : null;
            var setTiles = hasSets ? await ScheduleTiler.RenderTilesAsync(doc, page, name, ScheduleTiler.AreaFor(doc, page, ScheduleArea.HardwareSets), ct) : null;
            Sheets.Add((name, text, doorTiles, setTiles,
                DoorSheetFinder.TagLikeWords(doc, [page]).Count > DoorScheduleTool.DoorPartSize,
                SetHeadingRx().Matches(text).Count > DoorScheduleTool.SetPartSize));
        }

        // Handing: the plan pages the tool would pick, and the same crops it sends.
        var plans = DoorSheetFinder.FindPlanSheets(doc, DoorSheetFinder.TagLikeWords(doc, used), schedules.Select(s => s.PageIndex).ToHashSet(), ct)
            .Where(p => p.Use).Select(p => p.PageIndex).ToList();
        var hits = DoorSheetFinder.FindTags(doc, plans, Doors.Select(d => d.Door));
        var first = hits.GroupBy(h => h.Door, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var d in Doors.Where(d => first.ContainsKey(d.Door) && DoorScheduleLogic.IsHanding(d.Handing)).Take(HandingSample))
        {
            var h = first[d.Door];
            var region = DoorSheetFinder.CropAround(h.Box, doc.PageSize(h.PageIndex), DoorScheduleTool.CropPt);
            HandingCrops.Add((d, await doc.RenderPngAsync(h.PageIndex, DoorScheduleTool.CropPx, region, ct),
                $"door {d.Door}{(d.Slabs > 1 ? " (pair)" : "")} | {d.Location} | unit {d.Unit} | sheet {h.Sheet ?? $"p{h.PageIndex + 1}"}"));
        }
        if (HandingCrops.Count == 0) throw new EvalSetupException("Golden Hotel: no door tags found on the plan sheets.");
    }

    public void LoadGolden(string json)
    {
        using var g = JsonDocument.Parse(json);
        static string S(JsonElement e, string p) => e.TryGetProperty(p, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString() : "";
        foreach (var d in g.RootElement.GetProperty("doors").EnumerateArray())
            Doors.Add(new GoldenDoor(S(d, "door"), S(d, "unit"), S(d, "location"), S(d, "width"), S(d, "height"), S(d, "handing"), S(d, "hw"),
                int.TryParse(S(d, "slabs"), out var n) ? n : 1));
        foreach (var s in g.RootElement.GetProperty("sets").EnumerateArray())
        {
            var items = s.TryGetProperty("items", out var it) ? it.EnumerateArray().ToList() : [];
            Sets.Add(new GoldenSet(S(s, "set"), items.Count, items.Sum(i => Qty(S(i, "qty")))));
        }
        if (Doors.Count == 0 || Sets.Count == 0) throw new EvalSetupException("golden-hotel.json has no doors or no sets.");
    }

    public static int Qty(string? s) => Regex.Match(s ?? "", @"\d+") is { Success: true } m ? int.Parse(m.Value) : 0;

    /// <summary>"#1", "1", "HARDWARE SET #1", "SET 1" -> "1".</summary>
    public static string SetKey(string? s)
    {
        var t = Norm.Key(s).TrimStart('#');
        var m = Regex.Match(t, @"(?:SET|#)?#?(\d+[A-Z]?)$");
        return m.Success ? m.Groups[1].Value : t;
    }

    [GeneratedRegex(@"HARDWARE\s+SET|HDW\s+SET|HW\s+SET", RegexOptions.IgnoreCase)]
    private static partial Regex SetHeadingRx();
}

// =====================================================================================================
// Cut sheets: the first few WACC hardware items with a maker named, from the scheduled entry DWG names.
// =====================================================================================================

public sealed partial class CutSheetInputs
{
    public const int ItemCount = 3;
    private Task? _ready;
    public List<CutSheetItem> Items { get; } = [];

    public Task EnsureAsync(EvalContext ctx, CancellationToken ct) { lock (this) return _ready ??= Task.Run(() => Load(ctx), ct); }

    private void Load(EvalContext ctx)
    {
        var names = Directory.GetFiles(EvalFixtures.Need(ctx.Fixtures.WaccHardwareDwgs), "*.dwg")
            .Select(Path.GetFileNameWithoutExtension).Where(n => !n!.StartsWith('_')).Order(StringComparer.Ordinal);
        foreach (var n in names)
            if (Parse(n!) is { } item && Items.Count < ItemCount) Items.Add(item);
        if (Items.Count == 0) throw new EvalSetupException("WACC hardware: no entry DWG with a maker and model.");
    }

    /// <summary>"HW-02 HETTICH 9071226 SENSYS SOFT-CLOSE HINGE" -> tag HW-02, maker HETTICH, model 9071226, title the rest.</summary>
    public static CutSheetItem? Parse(string entryName)
    {
        var m = EntryRx().Match(entryName.Trim());
        if (!m.Success || entryName.Contains("SPECIFY", StringComparison.OrdinalIgnoreCase)) return null;
        var words = m.Groups["rest"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int model = Array.FindIndex(words, w => w.Any(char.IsDigit));
        if (model <= 0) return null;
        return new CutSheetItem(m.Groups["tag"].Value, "Hardware", string.Join(' ', words[(model + 1)..]),
            string.Join(' ', words[..model]), words[model], "", entryName);
    }

    /// <summary>The maker's key word for matching a web host or a spec's manufacturer ("KNAPE &amp; VOGT" -> "knape").</summary>
    public static string MakerKey(string mfr) =>
        mfr.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Norm.Letters).FirstOrDefault(w => w.Length >= 3) ?? Norm.Letters(mfr);

    [GeneratedRegex(@"^(?<tag>[A-Z]+-\d+[A-Z]?)\s+(?<rest>.+)$")]
    private static partial Regex EntryRx();
}

// =====================================================================================================
// Shop review: the tool itself is run with a recording client that answers "nothing found", so the eval
// replays exactly the requests the tool sends (plan-pairs + one review per picked sheet). Nothing is written.
// =====================================================================================================

public sealed class ShopReviewInputs
{
    /// <summary>The sheets of the live run (known findings in the 2026-12-15 reference redline).</summary>
    public static readonly string[] Picked = ["U-01A", "U-02A", "U-06F"];

    private Task? _ready;
    public ClaudeRequest? PlanPairs { get; private set; }
    public List<ClaudeRequest> Reviews { get; } = [];

    public Task EnsureAsync(EvalContext ctx, CancellationToken ct) { lock (this) return _ready ??= LoadAsync(ctx, ct); }

    private async Task LoadAsync(EvalContext ctx, CancellationToken ct)
    {
        var f = ctx.Fixtures;
        var capture = new RecordingClaude();
        var tool = new ShopDrawingReviewTool(capture, new PdfService(), new PdfMarkupWriter(), new ExcelService());
        var work = Path.Combine(ctx.OutDir, "work", "shop-review");
        Directory.CreateDirectory(work);
        var run = new ToolRunContext
        {
            Project = new ProjectContext(EvalFixtures.Need(f.GoldenHotel)),
            Inputs = new Dictionary<string, string>
            {
                [ShopDrawingReviewTool.InputShop] = EvalFixtures.Need(f.GhShopPdf),
                [ShopDrawingReviewTool.InputArch] = EvalFixtures.Need(f.GhArchPdf),
            },
            Host = new PickSheetsHost(Picked),
            Log = new NullRunScope(),
            Writer = new NoWriteWriter(),
            WorkFolder = work,
        };
        await tool.RunAsync(run, ct);
        PlanPairs = capture.Requests.FirstOrDefault(r => r.PromptId == ShopReviewPrompts.PlanPairsId);
        Reviews.AddRange(capture.Requests.Where(r => r.PromptId == ShopReviewPrompts.ReviewSheetId));
        if (PlanPairs is null || Reviews.Count == 0)
            throw new EvalSetupException($"Shop review capture: expected plan-pairs + {Picked.Length} reviews, got {capture.Requests.Count} request(s).");
    }

    /// <summary>The sheet a review request is about ("SHOP SHEET UNDER REVIEW: U-01A ...").</summary>
    public static string SheetOf(ClaudeRequest r) =>
        r.Parts.OfType<TextPart>().Select(t => t.Text).FirstOrDefault(t => t.StartsWith(ShopReviewPrompts.ShopSheetMarker, StringComparison.Ordinal))
            ?.Substring(ShopReviewPrompts.ShopSheetMarker.Length).Trim().Split(' ')[0] ?? "?";
}

/// <summary>Records every request and answers with the smallest schema-valid JSON (never spends).</summary>
public sealed class RecordingClaude : IClaudeClient
{
    public List<ClaudeRequest> Requests { get; } = [];

    public Task<ClaudeResult> AskAsync(ClaudeRequest request, CancellationToken ct = default)
    {
        lock (Requests) Requests.Add(request);
        return Task.FromResult(new ClaudeResult(SchemaSample.Minimal(request.JsonSchema), new ClaudeUsage("recording", 0, 0, 0)));
    }
}

internal sealed class PickSheetsHost(IReadOnlyCollection<string> sheets) : IToolHost
{
    public void Progress(string message, double? fraction = null) { }
    public Task<string> AskAsync(Question question, CancellationToken ct = default) => Task.FromResult(question.Options.FirstOrDefault() ?? "");
    public Task<bool> ConfirmAsync(string message, CancellationToken ct = default) => Task.FromResult(false);

    public Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct = default)
    {
        if (gate != ShopDrawingReviewTool.GateSheets) return Task.FromResult(new ReviewResult(false, tables));
        foreach (var r in tables[0].Rows)
            r[ReviewTables.ColReview] = sheets.Any(s => (r.GetValueOrDefault(ReviewTables.ColSheet) ?? "").Contains(s, StringComparison.OrdinalIgnoreCase)) ? "Y" : "N";
        return Task.FromResult(new ReviewResult(true, tables));
    }
}

internal sealed class NullRunScope : IRunScope
{
    public string RunId => "eval";
    public void Input(string path) { }
    public void Output(WriteResult result) { }
    public void Gate(string gate, string decision) { }
    public void Warning(string message) { }
    public void Usage(string model, long inputTokens, long outputTokens, decimal costUsd) { }
    public void Complete() { }
    public void Fail(Exception ex) { }
    public void Dispose() { }
}

/// <summary>The eval never writes into a project: any attempt is a bug.</summary>
internal sealed class NoWriteWriter : ISafeFileWriter
{
    public Task<WriteResult> CommitAsync(string tempFile, string targetPath, CancellationToken ct = default) => throw Refuse();
    public Task<WriteResult> WriteAllBytesAsync(string targetPath, byte[] data, CancellationToken ct = default) => throw Refuse();
    public void EnsureFolder(string path) => throw Refuse();
    public Task<WriteResult> ArchiveAsync(string path, CancellationToken ct = default) => throw Refuse();
    private static InvalidOperationException Refuse() => new("The model eval must not write into a project folder.");
}
