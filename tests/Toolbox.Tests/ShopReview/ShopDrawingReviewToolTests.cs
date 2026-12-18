using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents.Excel;
using Toolbox.Documents.Pdf;
using Toolbox.Tools;
using Toolbox.Tools.ShopReview;
using static Toolbox.Tests.Pdf.TestPdf;

namespace Toolbox.Tests.ShopReview;

public class ShopDrawingReviewToolTests
{
    /// <summary>Arch sheet: title block "SHEET TITLE / title / SHEET NUMBER / number" in the lower right.</summary>
    private static PageSpec ArchSheet(string sheet, string title, params Text[] extra) => new(1224, 792, Texts:
    [
        new("SHEET TITLE", 900, 130, 8), new(title, 900, 110, 12), new("SHEET NUMBER", 900, 80, 8), new(sheet, 1050, 40, 40),
        .. extra,
    ]);

    private static PageSpec ShopSheet(string sheet, string title, params Text[] extra) => new(1224, 792, Texts:
    [
        new(title, 950, 100, 12), new(sheet, 1080, 40, 30), new("WORK ORDER", 950, 140, 8),
        .. extra,
    ]);

    private sealed record Setup(ShopDrawingReviewTool Tool, ToolRunContext Ctx, SrFakeClaude Claude, SrHost Host, SrScope Log, string Root);

    private static Setup Make(Func<ClaudeRequest, string>? answer = null, Action<string, ReviewTable>? edit = null,
        Action<ClaudeRequest>? onAsk = null, string? scopeText = "U-06 | UNIT DOORS | 3'-0\" x 7'-0\" SCWD, PAINT GRADE")
    {
        var root = Path.Combine(TempDir(), "Test Hotel");
        var project = new ProjectContext(root);
        Directory.CreateDirectory(Path.Combine(root, "Drafting"));
        project.EnsureStandardFolders();
        var shop = Create(Path.Combine(project.PathOf(FolderStandard.ShopPdf), "Test Units (U).pdf"),
            ShopSheet("C-01A", "COVER", new Text("INDEX", 60, 700, 10), new Text("CONSTUCTION MANAGER", 60, 600, 10)),
            ShopSheet("F-02A", "LEVEL 2", new Text("224B", 300, 400, 8), new Text("212B TYPE 1 - RHR", 300, 350, 8)),
            ShopSheet("U-06A", "UNIT DOORS (TYPE 1)", new Text("PASSAGE LATCH", 200, 500, 8), new Text("WD-101 CASING SEE 4/A09.00", 200, 300, 8)));
        var arch = Create(Path.Combine(project.PathOf(FolderStandard.ArchPdfs), "Test CDs.pdf"),
            ArchSheet("A01.02", "LEVEL 2 PLAN"),
            ArchSheet("A09.00", "DETAILS", new Text("4", 300, 300, 30), new Text("BASE DETAIL", 340, 300, 10)),
            ArchSheet("A10.00", "DOOR SCHEDULE", new Text("224A 3'-0\" x 7'-0\" SCWD SET #2 PRIVACY", 100, 600, 9)),
            ArchSheet("E01.02", "LEVEL 2 - POWER PLAN"));
        answer ??= DefaultAnswer;
        var claude = new SrFakeClaude(answer) { OnAsk = onAsk };
        var host = new SrHost(edit);
        var log = new SrScope();
        var work = Path.Combine(TempDir(), "work");
        Directory.CreateDirectory(work);
        var options = new Dictionary<string, string>();
        if (scopeText is not null) options[ShopDrawingReviewTool.OptionScopeText] = scopeText;
        var ctx = new ToolRunContext
        {
            Project = project,
            Inputs = new Dictionary<string, string> { [ShopDrawingReviewTool.InputShop] = shop, [ShopDrawingReviewTool.InputArch] = arch },
            Host = host, Log = log, Writer = new SafeFileWriter(), WorkFolder = work, Options = options,
        };
        var tool = new ShopDrawingReviewTool(claude, new PdfService(), new PdfMarkupWriter(), new ExcelService(), clock: () => new DateTime(2026, 12, 17));
        return new Setup(tool, ctx, claude, host, log, root);
    }

    // Shop text is placed in user space (y up); the API frame is top-left, so y_api = 792 - y_user - height.
    internal static string DefaultAnswer(ClaudeRequest r) => r.PromptId switch
    {
        ShopReviewPrompts.PlanPairsId => Canned.Pairs(
            (1, "C-01A", "COVER", ["A10.00"]), (2, "F-02A", "LEVEL 2", ["A01.02", "A99.99"]), (3, "U-06A", "UNIT DOORS (TYPE 1)", ["A10.00"])),
        _ => SrFakeClaude.SheetOf(r) switch
        {
            "C-01A" => Canned.Findings(
                new Canned.F("sheet-index", "error", "TYPO", "\"CONSTUCTION\" S/B \"CONSTRUCTION\".", "CONSTUCTION", X: 60, Y: 180, W: 80, H: 12, ArchRefs: [])),
            "F-02A" => Canned.Findings(
                new("door-schedule", "error", "DOOR NUMBER", "DOOR NUMBER IS 224A PER A10.00. REVISE \"224B\".", "224B", X: 300, Y: 384),
                new("handing", "error", "212B HANDING", "A01.02 SHOWS THIS LEAF AS LH, NOT RHR.", "212B", X: 300, Y: 434, Confidence: 0.6, ArchRefs: ["A01.02"]),
                new("other", "note", "FALSE POSITIVE", "THIS ONE IS DROPPED AT THE GATE.", null, X: 600, Y: 600)),
            "U-06A" => Canned.Findings(
                new("hardware", "error", "SET #2 FUNCTION", "SET #2 IS A PRIVACY LATCH PER A10.00, NOT PASSAGE.", "PASSAGE LATCH", X: 200, Y: 284, Fix: "REVISE TO PRIVACY"),
                new("material", "question", "CASING MATERIAL", "NARRATIVE = MDF CASING, PRE-PRIMED. CONFIRM 11/16\" POPLAR.", "WD-101", X: 200, Y: 484, ScopeRefs: ["U-06 UNIT DOORS"])),
            _ => Canned.Findings(),
        },
    };

    private static void DropFalsePositive(string gate, ReviewTable t)
    {
        if (gate != ShopDrawingReviewTool.GateFindings) return;
        foreach (var r in t.Rows.Where(r => r[ReviewTables.ColTitle] == "FALSE POSITIVE")) r[ReviewTables.ColInclude] = "N";
    }

    [Fact]
    public void Tool_info_matches_the_spec()
    {
        var s = Make();
        Assert.Equal("shop-drawing-review", s.Tool.Info.Id);
        Assert.Equal(Department.Engineering, s.Tool.Info.Department);
        Assert.Equal("Review", s.Tool.Info.Group);
        Assert.Equal(FolderStandard.ShopPdf, s.Tool.Info.Inputs.Single(i => i.Key == "shop").StandardFolder);
        Assert.False(s.Tool.Info.Inputs.Single(i => i.Key == "narrative").Required);
        Assert.True(typeof(ShopDrawingReviewTool).IsPublic && !typeof(ShopDrawingReviewTool).IsAbstract);
    }

    [Fact]
    public async Task Writes_a_redline_with_the_log_first_and_one_cloud_and_callout_per_included_finding()
    {
        var s = Make(edit: DropFalsePositive);
        var outcome = await s.Tool.RunAsync(s.Ctx);
        Assert.True(outcome.Ok, outcome.Summary);
        var path = Assert.Single(outcome.Outputs).TargetPath;
        Assert.Equal(Path.Combine(s.Root, @"Drafting\3 Internal Redlines\Test Units (U) - REDLINE 2026-12-17.pdf"), path);
        Assert.Contains("5 markup(s)", outcome.Summary);
        Assert.Contains("dropped 1 of 6", outcome.Summary);

        // Requests: plan-pairs once, review-sheet per sheet with high effort and the deep tier.
        Assert.Equal(1, s.Claude.Requests.Count(r => r.PromptId == ShopReviewPrompts.PlanPairsId));
        var reviews = s.Claude.Requests.Where(r => r.PromptId == ShopReviewPrompts.ReviewSheetId).ToList();
        Assert.Equal(3, reviews.Count);
        Assert.All(reviews, r => { Assert.Equal("high", r.Effort); Assert.Equal("deep", r.Tier); });
        // U-06A's printed ref 4/A09.00 pairs it with A09.00, plus the A10.00 schedule; scope text is passed.
        var u06 = reviews.Single(r => SrFakeClaude.SheetOf(r) == "U-06A");
        var pairedText = u06.Parts.OfType<TextPart>().First(p => p.Text.StartsWith("ARCH SHEETS PAIRED")).Text;
        Assert.Contains("A09.00", pairedText);
        Assert.Contains("A10.00", pairedText);
        Assert.Contains(u06.Parts.OfType<TextPart>(), p => p.Text.Contains("PAINT GRADE"));
        Assert.DoesNotContain(reviews.SelectMany(r => r.Parts.OfType<ImagePart>()), i => i.Label!.Contains("E01.02"));
        // F-02A: Claude's made-up A99.99 is dropped.
        var f02 = reviews.Single(r => SrFakeClaude.SheetOf(r) == "F-02A");
        Assert.DoesNotContain("A99.99", f02.Parts.OfType<TextPart>().First(p => p.Text.StartsWith("ARCH SHEETS PAIRED")).Text);

        using var doc = OpenRead(path);
        Assert.Equal(4, doc.PageCount); // 1 log page + 3 shop pages
        using (var pig = new PdfService().Open(path))
        {
            var log = string.Join(" ", pig.Words(0).Select(w => w.Text));
            Assert.Contains("REDLINE COMMENT LOG", log);
            foreach (var n in new[] { "R-01", "R-05", "CONSTUCTION", "PRIVACY", "212B" }) Assert.Contains(n, log);
            Assert.DoesNotContain("FALSE POSITIVE", log);
            Assert.Equal("C-01A", pig.SheetNumber(1));
        }
        var annots = Enumerable.Range(0, doc.PageCount).SelectMany(p => Annots(doc, p).Select(a => (p, a))).ToList();
        var clouds = annots.Where(x => x.a.Elements.GetName("/IT") == "/PolygonCloud").ToList();
        var callouts = annots.Where(x => x.a.Elements.GetName("/IT") == "/FreeTextCallout").ToList();
        Assert.Equal(5, clouds.Count);
        Assert.Equal(5, callouts.Count);
        Assert.DoesNotContain(annots, x => x.p == 0);
        Assert.All(annots, x => Assert.Equal("Toolbox", x.a.Elements.GetString("/T")));
        var subjects = callouts.Select(x => x.a.Elements.GetString("/Subj")).ToHashSet();
        Assert.Contains("Hardware set", subjects);
        Assert.Contains("Sheet index & titles", subjects);
        var texts = callouts.Select(x => x.a.Elements.GetString("/Contents")).OrderBy(t => t).ToList();
        Assert.StartsWith("R-01  TYPO", texts[0]);
        Assert.Equal(2, callouts.Count(x => x.p == 2));
        Assert.Equal(2, callouts.Count(x => x.p == 3));

        var m = s.Tool.LastPlacement!;
        Assert.Equal(0, m.CalloutOverlaps);
        Assert.Equal(0, m.CloudOverlaps);
        Assert.Equal(0, m.WordsHit);
    }

    [Fact]
    public async Task Run_log_holds_counts_and_decisions_but_no_document_text()
    {
        var s = Make(edit: DropFalsePositive);
        var outcome = await s.Tool.RunAsync(s.Ctx);
        Assert.True(outcome.Ok, outcome.Summary);
        var all = string.Join("\n", s.Log.Entries.Where(e => !e.StartsWith("in ") && !e.StartsWith("out ")));
        foreach (var bad in new[] { "CONSTUCTION", "224B", "212B", "PRIVACY", "PASSAGE", "WD-101", "PAINT GRADE", "SCWD", "C-01A", "F-02A", "U-06A", "A10.00", "LEVEL 2", "TYPO" })
            Assert.DoesNotContain(bad, all);
        Assert.Contains("gate findings=5 of 6 included", all);
        Assert.Contains("gate shop-sheets=3 of 3 sheets", all);
        Assert.Equal(4, s.Log.Entries.Count(e => e.StartsWith("usage ")));
    }

    [Fact]
    public async Task Cancelling_during_the_review_stops_and_writes_nothing()
    {
        using var cts = new CancellationTokenSource();
        var s = Make(onAsk: r => { if (r.PromptId == ShopReviewPrompts.ReviewSheetId) cts.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Tool.RunAsync(s.Ctx, cts.Token));
        Assert.Equal(1, s.Claude.Requests.Count(r => r.PromptId == ShopReviewPrompts.ReviewSheetId));
        Assert.Empty(Directory.GetFiles(Path.Combine(s.Root, @"Drafting\3 Internal Redlines")));
    }

    [Fact]
    public async Task Rejecting_the_findings_gate_writes_nothing()
    {
        var s = Make();
        var host = new SrHost(rejectGate: ShopDrawingReviewTool.GateFindings);
        var ctx = new ToolRunContext
        {
            Project = s.Ctx.Project, Inputs = s.Ctx.Inputs, Host = host, Log = s.Log, Writer = s.Ctx.Writer,
            WorkFolder = s.Ctx.WorkFolder, Options = s.Ctx.Options,
        };
        var outcome = await s.Tool.RunAsync(ctx);
        Assert.False(outcome.Ok);
        Assert.Empty(outcome.Outputs);
        Assert.Empty(Directory.GetFiles(Path.Combine(s.Root, @"Drafting\3 Internal Redlines")));
        Assert.Contains("gate findings=cancelled", s.Log.Entries);
    }

    [Fact]
    public async Task Only_the_sheets_ticked_at_the_first_gate_are_reviewed_and_pairing_survives_a_claude_failure()
    {
        var s = Make(
            answer: r => r.PromptId == ShopReviewPrompts.PlanPairsId ? throw new HttpRequestException("down") : DefaultAnswer(r),
            edit: (gate, t) =>
            {
                if (gate == ShopDrawingReviewTool.GateSheets)
                    foreach (var r in t.Rows) r[ReviewTables.ColReview] = r[ReviewTables.ColSheet] == "U-06A" ? "Y" : "N";
            });
        var outcome = await s.Tool.RunAsync(s.Ctx);
        Assert.True(outcome.Ok, outcome.Summary);
        var review = Assert.Single(s.Claude.Requests, r => r.PromptId == ShopReviewPrompts.ReviewSheetId);
        Assert.Equal("U-06A", SrFakeClaude.SheetOf(review));
        Assert.Contains(s.Log.Entries, e => e.Contains("Pairing by Claude failed"));
        Assert.Contains("2 markup(s)", outcome.Summary);
    }

    [Fact]
    public async Task Missing_inputs_fail_politely()
    {
        var s = Make();
        var ctx = new ToolRunContext
        {
            Project = s.Ctx.Project, Inputs = new Dictionary<string, string>(), Host = s.Host, Log = s.Log,
            Writer = s.Ctx.Writer, WorkFolder = s.Ctx.WorkFolder,
        };
        var outcome = await s.Tool.RunAsync(ctx);
        Assert.False(outcome.Ok);
        Assert.Contains("shop drawing PDF", outcome.Summary);
    }
}
