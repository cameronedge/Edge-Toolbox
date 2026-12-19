using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Pdf;
using Toolbox.Tests.Claude;
using Toolbox.Tests.DoorSchedule;
using Toolbox.Tests.Materials;
using Toolbox.Tools;
using Toolbox.Tools.CutSheets;
using Toolbox.Tools.DoorSchedule;
using Toolbox.Tools.Materials;
using Toolbox.Tools.Prompts;
using Toolbox.Tools.ShopReview;

namespace Toolbox.Tests.Cost;

/// <summary>The estimate shown before Run: local math only, no Claude call.</summary>
public class CostEstimatorMathTests
{
    private const string Opus = "claude-opus-5-5", Sonnet = "claude-sonnet-5-5";

    [Fact]
    public void Image_and_text_tokens()
    {
        Assert.Equal(1680L * 1000 / 750, ClaudeCostEstimator.ImageTokens(1680, 1000));
        Assert.Equal(ClaudeCostEstimator.MaxImageTokens, ClaudeCostEstimator.ImageTokens(4000, 4000));
        Assert.Equal(0, ClaudeCostEstimator.ImageTokens(0, 10));
        Assert.Equal(0, ClaudeCostEstimator.TextTokens(0));
        Assert.Equal(3000 / 3 + 10, ClaudeCostEstimator.TextTokens(3000));
    }

    [Fact]
    public void Call_bound_prices_input_output_and_web_searches()
    {
        // 10K in at $4/M + 1K out at $20/M on Opus = 0.04 + 0.02
        Assert.Equal(0.06m, ClaudeCostEstimator.CallUpperBound(Opus, 10_000, 1000));
        // 2 web searches: $0.01 each + 12K result tokens each at the Sonnet input rate ($2/M)
        var web = ClaudeCostEstimator.CallUpperBound(Sonnet, 0, 0, webUses: 2);
        Assert.Equal(0.02m + 24_000m * 2 / 1_000_000, web);
    }

    [Fact]
    public void Upper_bound_of_a_request_matches_the_step_math()
    {
        var png = Png(1680, 1000);
        var r = new ClaudeRequest("p", "1", new string('s', 3000), [new ImagePart(png, "t"), new TextPart(new string('x', 300))], "{}", "deep", 2000);
        long tokens = ClaudeCostEstimator.PromptTokens(r.System, r.JsonSchema) + ClaudeCostEstimator.ImageTokens(1680, 1000)
                      + ClaudeCostEstimator.ImageOverheadTokens + ClaudeCostEstimator.TextTokens(300);
        Assert.Equal(Math.Round(ClaudeCostEstimator.CallUpperBound(Opus, tokens, 2000), 4), ClaudeCostEstimator.UpperBound(r, Opus));
    }

    [Fact]
    public void Cached_images_are_written_once_and_read_after()
    {
        var plain = CostStep.Of("Doors", Opus, 3, 1000, 10, 20_000, 4000);
        var cached = CostStep.Of("Doors", Opus, 3, 1000, 10, 20_000, 4000, cachedImages: true);
        Assert.True(cached.UpperUsd < plain.UpperUsd);
        Assert.Equal(30, cached.Images);
        Assert.Equal(CostStep.Of("x", Opus, 1, 1000, 10, 20_000, 4000).UpperUsd,
            CostStep.Of("x", Opus, 1, 1000, 10, 20_000, 4000, cachedImages: true).UpperUsd); // one call: nothing to read back
    }

    [Fact]
    public void Range_is_calibrated_to_40_to_75_percent_of_the_bound()
    {
        var e = new CostEstimate([new CostStep { Name = "A", Model = Opus, UpperUsd = 2.00m }]);
        Assert.Equal(0.80m, e.LowUsd);
        Assert.Equal(1.50m, e.HighUsd);
        Assert.Equal("Estimated Claude cost: about $0.80–$1.50", e.Summary);
        Assert.Equal("less than $0.01", CostEstimate.Range(0.001m, 0.004m));
        Assert.DoesNotContain("(", e.Summary);
    }

    [Fact]
    public void Rough_counts_are_labelled_and_the_breakdown_lists_model_images_calls()
    {
        var e = new CostEstimate([
            CostStep.Of("Finish schedule", Opus, 1, 5000, 42, 42 * 2240, 32000, focus: "reading the finish schedule", imageUnit: "drawing sections"),
            CostStep.Of("House rules", Sonnet, 1, 8000, 0, 0, 16000, rough: true),
        ]);
        Assert.True(e.Rough);
        Assert.StartsWith("Rough estimate of Claude cost: about $", e.Summary);
        var lines = e.Breakdown.Split('\n');
        Assert.StartsWith("Finish schedule: Opus, 42 images, 1 call, about $", lines[0]);
        Assert.EndsWith(", rough", lines[1]);
        Assert.Contains("Sonnet", lines[1]);
    }

    [Fact]
    public void A_step_over_half_and_over_a_dollar_is_named()
    {
        var big = new CostStep { Name = "Finish schedule", Focus = "reading the finish schedule", Model = Opus, Images = 42, ImageUnit = "drawing sections", UpperUsd = 3m };
        var small = new CostStep { Name = "House rules", Model = Sonnet, UpperUsd = 0.5m };
        var e = new CostEstimate([big, small]);
        Assert.Same(big, e.Dominant);
        Assert.Equal("Most of this is reading the finish schedule: 42 drawing sections on Opus", e.DominantText);

        Assert.Null(new CostEstimate([big with { UpperUsd = 1.2m }, small]).Dominant);     // high end under $1
        Assert.Null(new CostEstimate([big, small with { UpperUsd = 3m }]).Dominant);        // not over half
    }

    internal static byte[] Png(int w, int h)
    {
        var b = new byte[24];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(16), w);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(20), h);
        return b;
    }
}

public class RunConfirmTests
{
    [Fact]
    public void One_question_covers_the_budget_the_estimate_or_both()
    {
        // plain tools and runs under both limits: no question
        Assert.Null(ClaudeBudget.RunConfirmText(false, 50m, 10m, 9m, 2m));
        Assert.Null(ClaudeBudget.RunConfirmText(true, 5m, 10m, 1.5m, 2m));
        Assert.Null(ClaudeBudget.RunConfirmText(true, 5m, null, null, 2m));       // no estimate for this tool
        Assert.Null(ClaudeBudget.RunConfirmText(true, 5m, null, 9m, null));       // empty threshold = never ask

        Assert.Equal("This run is estimated at about $3.10. Run it?", ClaudeBudget.RunConfirmText(true, 0m, null, 3.10m, 2m));
        Assert.Equal("You're over your monthly Claude budget ($10.00). Run anyway?", ClaudeBudget.RunConfirmText(true, 11m, 10m, 1m, 2m));
        Assert.Equal("You're over your monthly Claude budget ($10.00), and this run is estimated at about $3.10. Run it anyway?",
            ClaudeBudget.RunConfirmText(true, 11m, 10m, 3.10m, 2m));
        Assert.Equal(2.00m, ClaudeBudget.DefaultConfirmOverUsd);
        Assert.Equal(2.00m, new AppSettings().ConfirmRunsOverUsd);
    }

    [Fact]
    public void Empty_threshold_is_saved_and_loaded_as_never_ask()
    {
        using var t = new Toolbox.Tests.Shell.P2Temp();
        var store = new JsonSettingsStore(t.Path);
        Assert.Equal(2.00m, store.Load().ConfirmRunsOverUsd); // no file: the default
        var s = store.Load(); s.ConfirmRunsOverUsd = null; store.Save(s);
        Assert.Null(store.Load().ConfirmRunsOverUsd);
        Assert.True(ClaudeBudget.TryParse("", out var none) && none is null);
    }
}

public class LedgerEstimateTests
{
    [Fact]
    public void Run_records_the_estimate_beside_the_actual()
    {
        using var t = new Toolbox.Tests.Shell.P2Temp();
        var ledger = new UsageLedger(t.Path);
        using (var s = new RunLog(null, "u", ledger).Start("door-schedule", new ProjectContext(t.Sub("P"))))
        {
            s.Estimate(0.80m, 1.50m);
            s.Usage("claude-opus-5-5", 1000, 100, 1.10m);
            s.Complete();
        }
        var e = Assert.Single(new UsageLedger(t.Path).Entries()); // read back from disk
        Assert.Equal(1.10m, e.CostUsd);
        Assert.Equal(0.80m, e.EstimateLowUsd);
        Assert.Equal(1.50m, e.EstimateHighUsd);
    }

    [Fact]
    public void Older_entries_have_no_estimate()
    {
        var e = new UsageEntry(DateTimeOffset.Now, "x", "P", 1, 1, 0.1m, "complete");
        Assert.Null(e.EstimateLowUsd);
        Assert.Null(e.EstimateHighUsd);
    }
}

/// <summary>What the built API request carries (a fake handler answers; nothing leaves the machine).</summary>
public class RequestParamTests
{
    private static readonly CutSheetItem Item = new("HW-04", "Hardware", "PULL", "TOP KNOBS", "TK-123", "SATIN NICKEL", "HW-04 PULL");

    private static async Task<string> BodyOf(ClaudeRequest r, string answer)
    {
        var h = new FakeAnthropicHandler().EnqueueMessage(answer);
        using var c = new ClaudeClient(() => "sk-test", handler: h, options: new ClaudeClientOptions { MaxRetries = 0, RefusalFallbacks = false });
        try { await c.AskAsync(r); } catch (Exception) { /* the fake answer may not match the schema; the body is what matters */ }
        return h.Bodies[0];
    }

    [Fact]
    public void Front_matter_caps_web_searches()
    {
        Assert.Equal(3, PromptRegistry.Default.Get(CutSheetPrompts.FindPdfId).WebMaxUses);
        Assert.Equal(2, PromptRegistry.Default.Get(CutSheetPrompts.AiSpecId).WebMaxUses);
        Assert.Equal(3, CutSheetPrompts.FindManufacturerPdf(Item).WebMaxUses);
        Assert.Equal(2, CutSheetPrompts.AiSpecSheet(Item).WebMaxUses);
        var p = PromptRegistry.Parse("---\nid: x\nversion: 1\nweb_max_uses: 4\n---\nhi", "{}");
        Assert.Equal(4, p.WebMaxUses);
        Assert.Null(p.ToRequest([new TextPart("a")]).WebMaxUses); // no web search, no cap sent
    }

    [Fact]
    public async Task Find_pdf_request_sends_web_search_20260318_with_max_uses_3()
    {
        var body = await BodyOf(CutSheetPrompts.FindManufacturerPdf(Item), "{}");
        Assert.Contains("\"web_search_20260318\"", body);
        Assert.Contains("\"max_uses\":3", body);
        Assert.DoesNotContain("web_search_20250305", body);
    }

    [Fact]
    public async Task Ai_spec_request_sends_max_uses_2()
    {
        var body = await BodyOf(CutSheetPrompts.AiSpecSheet(Item), "{}");
        Assert.Contains("\"web_search_20260318\"", body);
        Assert.Contains("\"max_uses\":2", body);
    }

    [Fact]
    public async Task Client_option_still_caps_the_request()
    {
        var h = new FakeAnthropicHandler().EnqueueMessage("{}");
        using var c = new ClaudeClient(() => "sk-test", handler: h, options: new ClaudeClientOptions { MaxRetries = 0, RefusalFallbacks = false, WebSearchMaxUses = 1 });
        try { await c.AskAsync(CutSheetPrompts.FindManufacturerPdf(Item)); } catch (Exception) { }
        Assert.Contains("\"max_uses\":1", h.Bodies[0]);
    }

    [Fact]
    public async Task Shop_review_sheet_v2_sends_no_cache_control()
    {
        var shop = new SheetEntry(0, "SD-101", "CASEWORK");
        var pair = new SheetPair(shop, [new ArchLink(3, "A501", PairReason.RefOnSheet, ["4"])]);
        var img = new LabelledImage(CostEstimatorMathTests.Png(1568, 1000), "tile");
        var r = ShopReviewPrompts.ReviewSheet(pair, (2592, 1728), "scope", [img, img], "arch text", [img, img, img], [], PromptRegistry.Default);
        Assert.False(r.CacheParts);
        var body = await BodyOf(r, "{}");
        Assert.DoesNotContain("cache_control", body);
    }
}

/// <summary>The schedule crop on the fixtures: fewer drawing sections, the schedule still inside.</summary>
public class ScheduleCropFixtureTests
{
    private static readonly PdfService Pdf = new();

    private static List<FinishSheetFinder.TextLine> LinesOn(Toolbox.Documents.IPdfDocument doc, int page) =>
        FinishSheetFinder.Lines(doc.Words(page).Where(w => w.Text.Trim().Length > 0).ToList()).ToList();

    private static bool IsSentence(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 8;

    [WaccFact]
    public void Wacc_finish_schedules_are_cropped_and_keep_every_material_tag()
    {
        using var doc = Pdf.Open(FinishHardwarePackageTests.TakeoffPdf);
        var sheets = FinishSheetFinder.FindScheduleSheets(doc).Where(c => c.Use).ToList();
        Assert.NotEmpty(sheets);
        int before = 0, after = 0;
        var leftOut = new List<string>();
        foreach (var s in sheets)
        {
            var full = ScheduleTiler.TableRegion(doc, s.PageIndex);
            var crop = ScheduleCrop.Find(doc, s.PageIndex, ScheduleArea.Finish);
            before += ScheduleTiler.PixelSizes(doc, s.PageIndex, full).Count;
            after += ScheduleTiler.PixelSizes(doc, s.PageIndex, crop.Region).Count;
            Assert.True(crop.Cropped, crop.Reason);
            Assert.Equal(Marks(FinishSheetFinder.TextIn(doc, s.PageIndex, crop.Region)).Count, FinishHardwarePackageTool.MarksOn(doc, [s.PageIndex]));
            // 100%: every line of the sheet that carries a material tag is inside the crop. The only lines allowed
            // outside are sentences of the general notes ("ALL WALLS TO BE PAINTED PT-01"), never a schedule cell.
            foreach (var l in LinesOn(doc, s.PageIndex).Where(l => Marks(l.Text).Count > 0 && Inside(full, l.Box) && !Inside(crop.Region, l.Box)))
            {
                Assert.True(IsSentence(l.Text), $"p{s.PageIndex + 1} {doc.SheetNumber(s.PageIndex)}: tag line outside the crop: {l.Text}");
                leftOut.Add($"{doc.SheetNumber(s.PageIndex)}: {string.Join(",", Marks(l.Text))}");
            }
        }
        // the two notes sentences found on A701 (DOC FF-1, PAINTED PT-01) and nothing else
        Assert.Equal(["A701: FF-1", "A701: PT-01"], leftOut.Order().ToArray());
        Assert.True(after <= before * 0.8, $"{before} -> {after}");
    }

    [GoldenPdfFact]
    public async Task Golden_hardware_sets_are_all_inside_the_crop_of_the_sheet_they_live_on()
    {
        using var doc = Pdf.Open(GoldenPdfFactAttribute.ArchSet);
        await doc.PrefetchAsync();
        var r = SetCheck(doc, DoorSheetFinder.FindScheduleSheets(doc).Where(c => c.Use).Select(c => c.PageIndex));
        Assert.Equal(3, r.Sets);          // HARDWARE SET #1-#3, all on A10.00
        Assert.Equal(3 + 3 + 4 + 5 + 8, r.Lines); // headings, door types and every item line (#1: 4 items, #2: 5, #3: 8)
        Assert.Equal(r.Lines, r.Inside);  // 100%
        Assert.Equal(["A10.00"], r.Sheets);
        Assert.Equal(2, r.TilesAfter);
    }

    [WaccFact]
    public void Wacc_hardware_sets_if_any_are_all_inside_the_crop()
    {
        using var doc = Pdf.Open(FinishHardwarePackageTests.TakeoffPdf);
        var r = SetCheck(doc, DoorSheetFinder.FindScheduleSheets(doc).Where(c => c.Use).Select(c => c.PageIndex));
        Assert.Equal(r.Lines, r.Inside);
    }

    /// <summary>
    /// Every "HARDWARE SET" / "HW SET" heading in the whole PDF must be on a sheet the tool sends to set extraction, and
    /// each heading plus every item line of its box (the lines in its column below it) must be inside that sheet's crop.
    /// </summary>
    private static (int Sets, int Lines, int Inside, List<string> Sheets, int TilesBefore, int TilesAfter) SetCheck(
        Toolbox.Documents.IPdfDocument doc, IEnumerable<int> used)
    {
        var heading = new System.Text.RegularExpressions.Regex(@"^(HARDWARE|HDW|HW)\.?\s+SET\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var sent = used.Where(p => DoorScheduleTool.SheetHolds(DoorScheduleTool.SheetText(doc, p)).Sets).ToHashSet();
        int sets = 0, lines = 0, inside = 0, before = 0, after = 0;
        var sheets = new List<string>();
        for (int p = 0; p < doc.PageCount; p++)
        {
            var all = LinesOn(doc, p);
            var heads = all.Where(l => heading.IsMatch(l.Text.Trim())).ToList();
            if (heads.Count == 0) continue;
            Assert.True(sent.Contains(p), $"p{p + 1} {doc.SheetNumber(p)} holds {heads.Count} hardware set(s) but is not sent to set extraction");
            sheets.Add(doc.SheetNumber(p) ?? $"p{p + 1}");
            var crop = ScheduleCrop.Find(doc, p, ScheduleArea.HardwareSets).Region;
            before += ScheduleTiler.PixelSizes(doc, p, ScheduleTiler.TableRegion(doc, p)).Count;
            after += ScheduleTiler.PixelSizes(doc, p, crop).Count;
            foreach (var h in heads)
            {
                sets++;
                // the set's box: lines starting in the heading's column, going down until a gap of 3 line heights
                var box = new List<FinishSheetFinder.TextLine> { h };
                double y = h.Box.Y + h.Box.H;
                foreach (var l in all.Where(l => Math.Abs(l.Box.X - h.Box.X) < 4 && l.Box.Y > h.Box.Y).OrderBy(l => l.Box.Y))
                {
                    if (heading.IsMatch(l.Text.Trim()) || l.Box.Y - y > 3 * Math.Max(h.Height, 6)) break;
                    box.Add(l);
                    y = l.Box.Y + l.Box.H;
                }
                Assert.True(box.Count >= 3, $"set '{h.Text}' has no item lines");
                foreach (var l in box)
                {
                    lines++;
                    bool inCrop = l.Box.X >= crop.X && l.Box.Y >= crop.Y && l.Box.X + l.Box.W <= crop.X + crop.W && l.Box.Y + l.Box.H <= crop.Y + crop.H;
                    Assert.True(inCrop, $"p{p + 1}: '{l.Text}' of '{h.Text}' is outside the hardware set crop");
                    inside++;
                }
            }
        }
        return (sets, lines, inside, sheets, before, after);
    }

    [GoldenPdfFact]
    public async Task Golden_door_schedule_is_cropped_and_keeps_every_door_tag()
    {
        using var doc = Pdf.Open(GoldenPdfFactAttribute.ArchSet);
        await doc.PrefetchAsync();
        var page = DoorSheetFinder.FindScheduleSheets(doc).First(c => c.Use).PageIndex;
        var full = ScheduleTiler.TableRegion(doc, page);
        int before = ScheduleTiler.PixelSizes(doc, page, full).Count;
        var doors = ScheduleCrop.Find(doc, page, ScheduleArea.Doors);
        Assert.True(doors.Cropped, doors.Reason);
        Assert.True(ScheduleTiler.PixelSizes(doc, page, doors.Region).Count < before);

        var tagSet = DoorSheetFinder.TagLikeWords(doc, [page]);
        var tags = doc.Words(page).Where(w => tagSet.Contains(w.Text.Trim()) && Inside(full, w.Box)).ToList();
        Assert.NotEmpty(tags);
        var outside = tags.Where(w => !Inside(doors.Region, w.Box)).Select(w => w.Text).ToList();
        Assert.True(outside.Count == 0, $"{outside.Count} of {tags.Count} door tags outside the crop: {string.Join(", ", outside.Take(20))}");
    }

    [Fact]
    public void A_sheet_without_a_title_falls_back_to_the_whole_table_area()
    {
        var doc = new FakePdfDoc(@"C:\fake\notes.pdf", [("A1", FakePdfDoc.Layout(0, "GENERAL NOTES", "SEE SHEET A2"))]);
        var r = ScheduleCrop.Find(doc, 0, ScheduleArea.Finish);
        Assert.False(r.Cropped);
        Assert.Equal(ScheduleTiler.TableRegion(doc, 0), r.Region);
    }

    private static bool Inside(RectPt r, RectPt b) =>
        b.X + b.W / 2 >= r.X && b.X + b.W / 2 <= r.X + r.W && b.Y + b.H / 2 >= r.Y && b.Y + b.H / 2 <= r.Y + r.H;

    private static HashSet<string> Marks(string text) =>
        System.Text.RegularExpressions.Regex.Matches(text.ToUpperInvariant(), @"\b[A-Z]{1,4}-\d{1,4}[A-Z]?\b").Select(m => m.Value).ToHashSet();
}

/// <summary>Tool estimates on the fixtures (fake Claude: the estimate never calls it).</summary>
public class ToolEstimateFixtureTests
{
    [WaccFact]
    public async Task Finish_package_estimate_names_the_schedule_read()
    {
        var claude = new FakeClaude();
        var tool = new FinishHardwarePackageTool(claude, new PdfService(), new Toolbox.Documents.Excel.ExcelService(), new NoCadRunner(), new FixedRules());
        var est = await ToolCostEstimates.EstimateAsync(tool, new CostEstimateContext
        {
            Inputs = new Dictionary<string, string> { [FinishHardwarePackageTool.InputPdf] = FinishHardwarePackageTests.TakeoffPdf },
        });
        Assert.NotNull(est);
        Assert.Equal(0, claude.Calls);
        Assert.Contains(est!.Steps, s => s.Name == "Finish schedule" && s.Model == "claude-opus-5-5" && s.Images > 0);
        Assert.Contains(est.Steps, s => s.Name == "House rules" && s.Rough);
        Assert.True(est.HighUsd > est.LowUsd);
        Assert.StartsWith("Rough estimate of Claude cost: about $", est.Summary);
    }

    [GoldenPdfFact]
    public async Task Door_schedule_estimate_reads_doors_and_sets_in_parts()
    {
        var claude = new FakeClaude();
        var tool = new DoorScheduleTool(claude, new PdfService(), new Toolbox.Documents.Excel.ExcelService());
        var est = await ToolCostEstimates.EstimateAsync(tool, new CostEstimateContext
        {
            Inputs = new Dictionary<string, string> { [DoorScheduleTool.InputPdf] = GoldenPdfFactAttribute.ArchSet },
        });
        Assert.NotNull(est);
        Assert.Equal(0, claude.Calls);
        var doors = Assert.Single(est!.Steps, s => s.Name == "Door schedule");
        Assert.True(doors.Calls >= 1 && doors.Images > 0, $"{doors.Calls} parts, {doors.Images} images");
        Assert.Contains(est.Steps, s => s.Name == "Hardware sets");
    }

    [Fact]
    public async Task A_tool_without_an_estimator_or_inputs_shows_none()
    {
        Assert.Null(await ToolCostEstimates.EstimateAsync(new Toolbox.Tests.Shell.FakePlainTool(), new CostEstimateContext { Inputs = new Dictionary<string, string>() }));
        var tool = new FinishHardwarePackageTool(new FakeClaude(), new PdfService(), new Toolbox.Documents.Excel.ExcelService(), new NoCadRunner(), new FixedRules());
        Assert.Null(await ToolCostEstimates.EstimateAsync(tool, new CostEstimateContext { Inputs = new Dictionary<string, string>() }));
    }
}

/// <summary>A Claude client that counts calls and never answers (estimates must not call it).</summary>
internal sealed class FakeClaude : IClaudeClient
{
    public int Calls { get; private set; }
    public Task<ClaudeResult> AskAsync(ClaudeRequest request, CancellationToken ct = default)
    {
        Calls++;
        throw new InvalidOperationException("No Claude calls in an estimate.");
    }
}
