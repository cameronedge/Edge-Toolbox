using ClosedXML.Excel;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Excel;
using Toolbox.Documents.Pdf;
using Toolbox.Tests.Core;
using Toolbox.Tests.Materials;
using Toolbox.Tools;
using Toolbox.Tools.DoorSchedule;
using Xunit.Abstractions;

namespace Toolbox.Tests.DoorSchedule;

public sealed class GoldenPdfFactAttribute : FactAttribute
{
    public const string ArchSet = @"C:\dev\Toolbox-fixtures\GoldenHotel\Drafting\0 Architecturals\PDFs\05_The Golden Hotel - Guestrooms Drawings (90_ CDs).pdf";
    public GoldenPdfFactAttribute()
    {
        if (!File.Exists(ArchSet)) Skip = "Golden Hotel fixture not found.";
    }
}

public sealed class DoorScheduleToolTests(ITestOutputHelper output)
{
    internal sealed record Run(DoorScheduleTool Tool, ToolRunContext Ctx, FakeHost Host, FakeScope Log, FakeClaude Claude, DoorScheduleData Golden);

    internal static Run NewRun(string root, IPdfService? pdf = null, bool scope = true, string pdfPath = @"C:\fake\Golden.pdf")
    {
        var golden = GoldenHotel.Load();
        var project = new ProjectContext(root);
        project.EnsureStandardFolders();
        var work = Path.Combine(root, "..", "work-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(work);
        var inputs = new Dictionary<string, string> { [DoorScheduleTool.InputPdf] = pdfPath };
        if (!File.Exists(pdfPath)) { Directory.CreateDirectory(Path.Combine(work, "in")); inputs[DoorScheduleTool.InputPdf] = Path.Combine(work, "in", "Golden.pdf"); File.WriteAllText(inputs[DoorScheduleTool.InputPdf], "%PDF fake"); }
        if (scope)
        {
            var png = Path.Combine(work, "scope.png");
            File.WriteAllBytes(png, FakePdfDoc.Png);
            inputs[DoorScheduleTool.InputScope] = png;
        }
        var claude = new FakeClaude(GoldenCanned.Answer(golden));
        var host = new FakeHost();
        var log = new FakeScope();
        var tool = new DoorScheduleTool(claude, pdf ?? new FakePdfService(GoldenCanned.Pdf(golden)), new ExcelService());
        var ctx = new ToolRunContext
        {
            Project = project, Inputs = inputs, Host = host, Log = log, Writer = new SafeFileWriter(), WorkFolder = Path.GetFullPath(work),
            Options = new Dictionary<string, string> { [DoorScheduleTool.OptionDate] = golden.Date },
        };
        return new Run(tool, ctx, host, log, claude, golden);
    }

    private static string Output(string root) => Path.Combine(root, @"Drafting\8 Narratives", Path.GetFileName(root) + " - Door Schedule.xlsx");

    [Fact]
    public void Tool_info_and_DI_shape()
    {
        var t = typeof(DoorScheduleTool);
        Assert.True(t.IsPublic && !t.IsAbstract);
        Assert.Single(t.GetConstructors());
        using var tmp = new TempDir("doors-info");
        var run = NewRun(Path.Combine(tmp.Path, "P"));
        var info = run.Tool.Info;
        Assert.Equal("door-schedule", info.Id);
        Assert.Equal(Department.Engineering, info.Department);
        Assert.Equal("Schedules", info.Group);
        Assert.True(info.Inputs.Single(i => i.Key == DoorScheduleTool.InputPdf).Required);
        Assert.False(info.Inputs.Single(i => i.Key == DoorScheduleTool.InputScope).Required);
        Assert.Contains(".xlsx", info.Inputs.Single(i => i.Key == DoorScheduleTool.InputScope).Extensions);
        foreach (var id in new[] { DoorPrompts.ExtractDoorsId, DoorPrompts.ExtractSetsId, DoorPrompts.HandingId, DoorPrompts.ScopeId })
            Assert.Equal("1", Toolbox.Tools.Prompts.PromptRegistry.Default.Get(id, "1").Version);
        // v2 (live Golden Hotel run): connector openings are pairs; no wasted cache writes on the extractions.
        var reg = Toolbox.Tools.Prompts.PromptRegistry.Default;
        Assert.Contains("room-connector", reg.Get(DoorPrompts.ExtractDoorsId, DoorPrompts.ExtractVersion).System);
        Assert.Contains("Comm. Pair", reg.Get(DoorPrompts.HandingId, DoorPrompts.HandingVersion).System);
        Assert.False(reg.Get(DoorPrompts.ExtractSetsId, DoorPrompts.ExtractVersion).CacheParts);
    }

    [Fact]
    public async Task Golden_Hotel_end_to_end_reproduces_the_known_good_schedule()
    {
        using var tmp = new TempDir("doors-e2e");
        var root = Path.Combine(tmp.Path, "The Golden Hotel - Guestrooms L2-L4"); // the project name the reference was written with
        var run = NewRun(root);
        DoorScheduleData? approved = null;
        run.Host.OnReview = (gate, tables) =>
        {
            if (gate.Contains("door schedule", StringComparison.OrdinalIgnoreCase) && tables.Count == 3)
                approved = DoorReview.FromTables(tables, new DoorScheduleData { Project = run.Golden.Project, Date = run.Golden.Date });
            return new ReviewResult(true, tables);
        };
        var outcome = await run.Tool.RunAsync(run.Ctx);
        output.WriteLine(outcome.Summary);
        foreach (var e in run.Log.Events) output.WriteLine("  " + e);
        Assert.True(outcome.Ok, outcome.Summary);

        // gate 1: A10.00 pre-selected, the sheet index not; enlarged plans pre-selected, the one-tag elevation sheet not
        var (g1, t1) = run.Host.Reviews[0];
        Assert.Contains("sheets", g1);
        Assert.Contains(t1[0].Rows, r => r["Sheet"] == "A10.00" && r["Use"] == "Y");
        Assert.Contains(t1[0].Rows, r => r["Sheet"] == "A00.01" && r["Use"] == "N");
        Assert.Equal(10, t1[1].Rows.Count(r => r["Use"] == "Y" && r["Sheet"].StartsWith("A01.")));
        Assert.Contains(t1[1].Rows, r => r["Sheet"] == "A05.06" && r["Use"] == "N");

        // Claude: two extractions (deep, cached tiles), the scope check, handing batches of <= 8 crops
        var ids = run.Claude.Requests.Select(r => r.PromptId).ToList();
        Assert.Equal([DoorPrompts.ExtractDoorsId, DoorPrompts.ExtractSetsId, DoorPrompts.ScopeId], ids.Take(3));
        Assert.All(run.Claude.Requests.Take(2), r => { Assert.Equal("deep", r.Tier); Assert.False(r.CacheParts); Assert.Equal(DoorPrompts.ExtractVersion, r.PromptVersion); });
        var handing = run.Claude.Requests.Where(r => r.PromptId == DoorPrompts.HandingId).ToList();
        Assert.Equal(4, handing.Count); // 31 tags found (303A isn't on the plans): 8 + 8 + 8 + 7
        Assert.All(handing, r => Assert.InRange(r.Parts.OfType<ImagePart>().Count(), 1, DoorScheduleTool.HandingBatch));
        Assert.Contains("BHMA", handing[0].System);
        Assert.Contains("bedroom side", FakeClaude.TextOf(handing[0]));
        Assert.DoesNotContain(handing, r => FakeClaude.TextOf(r).Contains("303A"));

        // the quiz, defaults first (the user's saved Golden Hotel choices)
        var q = run.Host.Questions;
        Assert.Equal("Map to #1 (BATHROOM DOOR (PASSAGE))", q.Single(x => x.Id == "named-set-PASSAGE SET").Options[0]);
        Assert.Equal("Map to #2 (BATHROOM DOOR (PRIVACY))", q.Single(x => x.Id == "named-set-PRIVACY SET").Options[0]);
        Assert.Equal(DoorScheduleTool.IncludeFlag, q.Single(x => x.Id == "separate-assemblies").Options[0]);
        Assert.Contains("223B", q.Single(x => x.Id == "separate-assemblies").Text);
        var mm = q.Single(x => x.Id == "mismatches");
        Assert.Equal(DoorScheduleTool.FlagMismatches, mm.Options[0]);
        Assert.Contains("Thumb turns", mm.Text);
        Assert.Contains("Set #2 openings", mm.Text);
        Assert.Equal(DoorScheduleTool.HandingFromPlans, q.Single(x => x.Id == "handing").Options[0]);

        // review gate: three tables; inferred handing and mismatches flagged
        var (g2, t2) = run.Host.Reviews[1];
        Assert.Equal([DoorReview.OpeningsTitle, DoorReview.HardwareTitle, DoorReview.RoughTitle], t2.Select(t => t.Title));
        Assert.Equal(DoorReview.OpeningColumns, t2[0].Columns);
        int i303 = t2[0].Rows.FindIndex(r => r["Door"] == "303A");
        Assert.Contains("inferred", t2[0].Flags[i303]);
        Assert.Contains(t2[1].Flags.Values, f => f.Contains("added scope"));
        Assert.Contains(t2[1].Flags.Values, f => f.Contains("x16"));
        Assert.Equal("3'-2\"", t2[2].Rows[0]["RO Width"]);
        Assert.Equal("7'-1 1/2\"", t2[2].Rows[0]["RO Height"]);

        // the approved data is the golden answer (303A's note says how its handing was inferred)
        Assert.NotNull(approved);
        Assert.Equal(run.Golden.Doors.Count, approved!.Doors.Count);
        for (int i = 0; i < run.Golden.Doors.Count; i++)
        {
            var g = run.Golden.Doors[i];
            var a = approved.Doors[i];
            if (g.Door == GoldenCanned.HiddenTag)
            {
                Assert.StartsWith("Handing per L2 stack", a.Notes);
                a = a with { Notes = g.Notes };
            }
            Assert.Equal(g, a);
        }
        Assert.Equal(run.Golden.Sets.Count, approved.Sets.Count);
        for (int i = 0; i < run.Golden.Sets.Count; i++)
        {
            Assert.Equal((run.Golden.Sets[i].Set, run.Golden.Sets[i].Title, run.Golden.Sets[i].Subtitle), (approved.Sets[i].Set, approved.Sets[i].Title, approved.Sets[i].Subtitle));
            Assert.Equal(run.Golden.Sets[i].Items, approved.Sets[i].Items);
        }
        Assert.Equal(run.Golden.ExtraBlocks.Single().Items, approved.ExtraBlocks.Single().Items);

        // workbook: saved in Drafting\8 Narratives, cell-for-cell the PowerShell result except 303A's note
        var path = Output(root);
        Assert.True(File.Exists(path));
        GoldenHotel.Keep(path, "GoldenHotel - Door Schedule (tool, fake Claude).xlsx");
        Assert.Empty(DoorScheduleWorkbookWriter.Verify(path, out _, out _));
        using (var mine = new XLWorkbook(path))
        using (var refWb = new XLWorkbook(GoldenHotel.ReferencePath))
        {
            foreach (var sheet in new[] { DoorScheduleWorkbookWriter.OpeningSheet, DoorScheduleWorkbookWriter.HardwareSheet, DoorScheduleWorkbookWriter.CountsSheet, DoorScheduleWorkbookWriter.RoughSheet })
            {
                var a = refWb.Worksheet(sheet);
                var b = mine.Worksheet(sheet);
                foreach (var c in a.CellsUsed(XLCellsUsedOptions.Contents))
                {
                    var addr = c.Address.ToString()!;
                    if (sheet == DoorScheduleWorkbookWriter.OpeningSheet && addr == "W" + (26 + run.Golden.Doors.FindIndex(d => d.Door == GoldenCanned.HiddenTag))) continue;
                    var mc = b.Cell(addr);
                    Assert.True((c.HasFormula ? c.FormulaA1 : c.GetString()) == (mc.HasFormula ? mc.FormulaA1 : mc.GetString()), $"{sheet}!{addr}: ref '{c.GetString()}' vs '{mc.GetString()}'");
                }
            }
            var os = mine.Worksheet(DoorScheduleWorkbookWriter.OpeningSheet);
            Assert.Equal(33, os.Cell("L22").Value.GetNumber());
        }

        // summary: openings per set, slabs, types, numbered mismatches
        Assert.Contains("32 openings (#1: 13, #2: 18, #3: 1), 33 slabs, 6 door types", outcome.Summary);
        Assert.Contains("Scope mismatches:\n1. Set #2 openings: schedule 18 vs sheet tally 16", outcome.Summary);
        Assert.Contains("2. Thumb turns: schedule 18 vs scope U-06 16 vs sheet tally 16", outcome.Summary);
        Assert.Contains("303A", outcome.Summary);
        Assert.Contains(run.Log.Events, e => e.StartsWith("output " + path));
    }

    [Fact]
    public async Task Declining_the_sheet_check_writes_nothing()
    {
        using var tmp = new TempDir("doors-decline");
        var root = Path.Combine(tmp.Path, "P");
        var run = NewRun(root);
        run.Host.OnReview = (_, t) => new ReviewResult(false, t);
        var outcome = await run.Tool.RunAsync(run.Ctx);
        Assert.False(outcome.Ok);
        Assert.Empty(run.Claude.Requests);
        Assert.False(File.Exists(Output(root)));
    }

    [Fact]
    public async Task VIF_handing_and_no_scope_input_skip_those_Claude_calls()
    {
        using var tmp = new TempDir("doors-vif");
        var root = Path.Combine(tmp.Path, "P");
        var run = NewRun(root, scope: false);
        run.Host.Answers["handing"] = DoorScheduleTool.HandingVif;
        run.Host.Answers["named-set"] = DoorScheduleTool.KeepSeparate;
        var outcome = await run.Tool.RunAsync(run.Ctx);
        Assert.True(outcome.Ok, outcome.Summary);
        Assert.Equal([DoorPrompts.ExtractDoorsId, DoorPrompts.ExtractSetsId], run.Claude.Requests.Select(r => r.PromptId));
        var openings = run.Host.Reviews[1].Tables[0];
        Assert.All(openings.Rows, r => Assert.Equal("VIF", r["Handing"]));
        // named sets kept separate: flagged as having no block, and the workbook warns about them
        int i210 = openings.Rows.FindIndex(r => r["Door"] == "210A");
        Assert.Equal("PASSAGE SET", openings.Rows[i210]["HW Set"]);
        Assert.Contains("no hardware block", openings.Flags[i210]);
        // with the privacy-named doors kept out of #2, set #2 has 16 openings = the sheet tally: nothing to list
        Assert.DoesNotContain("Scope mismatches", outcome.Summary);
        Assert.DoesNotContain("Thumb turns", outcome.Summary);
        Assert.Contains(run.Log.Events, e => e.Contains("no block") && e.Contains("210A"));
    }

    [Fact]
    public async Task Review_edits_reach_the_workbook()
    {
        using var tmp = new TempDir("doors-edit");
        var root = Path.Combine(tmp.Path, "P");
        var run = NewRun(root);
        run.Host.OnReview = (gate, tables) =>
        {
            if (tables.Count == 3)
            {
                tables[0].Rows[0]["Handing"] = "LHR";
                tables[2].Rows[0]["RO Width"] = "3'-2 1/2\"";
            }
            return new ReviewResult(true, tables);
        };
        Assert.True((await run.Tool.RunAsync(run.Ctx)).Ok);
        using var wb = new XLWorkbook(Output(root));
        Assert.Equal("LHR", wb.Worksheet(DoorScheduleWorkbookWriter.OpeningSheet).Cell("J26").GetString());
        Assert.Equal("3'-2 1/2\"", wb.Worksheet(DoorScheduleWorkbookWriter.RoughSheet).Cell("E14").GetString());
    }

    [Fact]
    public async Task A_second_run_archives_the_first_workbook()
    {
        using var tmp = new TempDir("doors-archive");
        var root = Path.Combine(tmp.Path, "P");
        Assert.True((await NewRun(root).Tool.RunAsync(NewRun(root).Ctx)).Ok);
        var second = NewRun(root);
        var outcome = await second.Tool.RunAsync(second.Ctx);
        Assert.Contains("previous copy is in Archive", outcome.Summary);
        Assert.Single(Directory.GetFiles(Path.Combine(root, @"Drafting\8 Narratives\Archive")));
    }

    [Fact]
    public void Narrative_scope_lines_are_door_lines_only()
    {
        // the filter used on narrative / PDF scope text
        var rx = typeof(DoorScheduleTool).GetMethod("DoorLineRx", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var cw = typeof(DoorScheduleTool).GetMethod("CaseworkRx", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        bool Door(string s) => ((System.Text.RegularExpressions.Regex)rx.Invoke(null, null)!).IsMatch(s) && !((System.Text.RegularExpressions.Regex)cw.Invoke(null, null)!).IsMatch(s);
        Assert.True(Door("Pre-hung SCWD doors w/ hardware"));
        Assert.True(Door("Thumb turns (16)"));
        Assert.False(Door("Base cabinet doors, plam"));
        Assert.False(Door("Reception desk"));
    }

    [GoldenPdfFact]
    public async Task Real_Golden_Hotel_set_finds_the_sheets_and_door_tags()
    {
        using var tmp = new TempDir("doors-real");
        var root = Path.Combine(tmp.Path, "The Golden Hotel");
        var run = NewRun(root, new PdfService(), pdfPath: GoldenPdfFactAttribute.ArchSet);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var outcome = await run.Tool.RunAsync(run.Ctx);
        output.WriteLine($"{sw.Elapsed.TotalSeconds:0.0}s {outcome.Summary}");
        Assert.True(outcome.Ok, outcome.Summary);
        var (_, t1) = run.Host.Reviews[0];
        foreach (var r in t1.SelectMany(t => t.Rows)) output.WriteLine(string.Join(" | ", r.Values));
        Assert.Equal(["A10.00"], t1[0].Rows.Where(r => r["Use"] == "Y").Select(r => r["Sheet"]));
        Assert.Contains(t1[0].Rows, r => r["Sheet"] == "A00.01" && r["Use"] == "N");
        var plans = t1[1].Rows.Where(r => r["Use"] == "Y").Select(r => r["Sheet"]).ToList();
        Assert.All(Enumerable.Range(14, 10).Select(n => $"A01.{n}"), s => Assert.Contains(s, plans));
        // extraction got high-resolution tiles of A10.00
        Assert.InRange(run.Claude.Requests[0].Parts.OfType<ImagePart>().Count(), 4, Toolbox.Tools.Materials.ScheduleTiler.MaxTiles);
        // every door tag the real plans show was cropped and sent to the handing reader
        var sent = run.Claude.Requests.Where(r => r.PromptId == DoorPrompts.HandingId).SelectMany(r => r.Parts.OfType<ImagePart>()).ToList();
        output.WriteLine($"{sent.Count} handing crops");
        Assert.True(sent.Count >= 30, $"{sent.Count} crops");
        Assert.All(sent, p => Assert.True(p.Png.Length > 1000));
        Assert.True(File.Exists(Output(root)));
        GoldenHotel.Keep(Output(root), "GoldenHotel - Door Schedule (real PDF, fake Claude).xlsx");
        File.WriteAllBytes(Path.Combine(tmp.Path, "crop0.png"), sent[0].Png);
        GoldenHotel.Keep(Path.Combine(tmp.Path, "crop0.png"), "handing-crop-sample.png");
    }
}
