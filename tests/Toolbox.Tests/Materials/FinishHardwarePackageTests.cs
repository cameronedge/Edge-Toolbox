using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Cad;
using Toolbox.Documents.Excel;
using Toolbox.Documents.Pdf;
using Toolbox.Tests.Core;
using Toolbox.Tools;
using Toolbox.Tools.Materials;
using Toolbox.Tools.Prompts;
using Xunit.Abstractions;

namespace Toolbox.Tests.Materials;

/// <summary>Skips when the WACC fixture isn't on this PC.</summary>
public sealed class WaccFactAttribute : FactAttribute
{
    public WaccFactAttribute()
    {
        if (!File.Exists(FinishHardwarePackageTests.TakeoffPdf)) Skip = "WACC fixture not found.";
    }
}

public sealed class FinishHardwarePackageTests(ITestOutputHelper output)
{
    public const string Fixture = @"C:\dev\Toolbox-fixtures\WACC";
    public static readonly string TakeoffPdf = Path.Combine(Fixture, @"Drafting\0 Architecturals\PDFs\WACC_Amenity_Millwork_Takeoff_12-08-2026.pdf");
    public static readonly string Narrative = Path.Combine(Fixture, @"Drafting\8 Narratives\Waldorf Astoria Narrative.xlsx");

    internal sealed record Run(FinishHardwarePackageTool Tool, ToolRunContext Ctx, FakeHost Host, FakeScope Log, FakeClaude Claude);

    internal static Run NewRun(string root, ICadRunner? cad = null, ISafeFileWriter? writer = null, IReadOnlyDictionary<string, string>? inputs = null,
        Toolbox.Tools.CutSheets.ICutSheetBuilder? cutSheets = null, string runName = "run")
    {
        var project = new ProjectContext(root);
        project.EnsureStandardFolders();
        var host = new FakeHost();
        var log = new FakeScope();
        var claude = new FakeClaude(WaccCanned.Answer);
        var work = Path.Combine(root, "..", "work-" + runName + "-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(work);
        var tool = new FinishHardwarePackageTool(claude, new PdfService(), new ExcelService(), cad ?? new NoCadRunner(), new FixedRules(), cutSheets);
        var ctx = new ToolRunContext
        {
            Project = project,
            Inputs = inputs ?? new Dictionary<string, string> { [FinishHardwarePackageTool.InputPdf] = TakeoffPdf },
            Host = host,
            Log = log,
            Writer = writer ?? new SafeFileWriter(),
            WorkFolder = Path.GetFullPath(work),
        };
        return new Run(tool, ctx, host, log, claude);
    }

    private static string WorkbookPath(string root) =>
        Path.Combine(root, @"Drafting\6 Materials & Hardware", Path.GetFileName(root) + " Millwork Materials.xlsx");

    [WaccFact]
    public async Task EndToEnd_fake_Claude_gives_the_right_gates_and_workbook()
    {
        using var tmp = new TempDir("fhp");
        var root = Path.Combine(tmp.Path, "Test Project");
        var run = NewRun(root, inputs: new Dictionary<string, string>
        {
            [FinishHardwarePackageTool.InputPdf] = TakeoffPdf,
            [FinishHardwarePackageTool.InputNarrative] = Narrative,
        });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var outcome = await run.Tool.RunAsync(run.Ctx);
        output.WriteLine($"{sw.Elapsed.TotalSeconds:0.0}s: {outcome.Summary}");
        foreach (var p in run.Host.Progresses) output.WriteLine("  progress: " + p);

        Assert.True(outcome.Ok, outcome.Summary);

        // Gate 1: the sheet list, A700 + A701 pre-selected, elevation sheets that only reference the schedule not.
        var (gate1, sheetTables) = run.Host.Reviews[0];
        Assert.Contains("sheets", gate1);
        var sheets = sheetTables[0].Rows;
        Assert.Equal(["Page", "Sheet", "Title", "Use"], sheetTables[0].Columns);
        Assert.Contains(sheets, r => r["Sheet"] == "A701" && r["Use"] == "Y" && r["Title"].Contains("FINISH SCHEDULE"));
        Assert.Contains(sheets, r => r["Sheet"] == "A700" && r["Use"] == "Y");
        Assert.All(sheets.Where(r => r["Use"] == "Y"), r => Assert.Matches("^A70[01]$", r["Sheet"]));
        Assert.Contains(sheets, r => r["Sheet"] == "A762" && r["Use"] == "N");

        // Claude calls: scope, two extractions (cached tiles), house rules twice (the oak answer re-applies the rules).
        Assert.Equal([ScopePrompts.ReadTakeoffScopeId, MaterialsPrompts.ExtractId, MaterialsPrompts.ExtractId, MaterialsPrompts.HouseRulesId, MaterialsPrompts.HouseRulesId],
            run.Claude.Requests.Select(r => r.PromptId));
        var scopeReq = run.Claude.Requests[0];
        Assert.Contains(scopeReq.Parts.OfType<ImagePart>(), p => p.Label!.StartsWith("takeoff page"));
        Assert.Contains(scopeReq.Parts.OfType<ImagePart>(), p => p.Label!.Contains("TAKEOFF KEY"));
        Assert.All(run.Claude.Requests.Where(r => r.PromptId == MaterialsPrompts.ExtractId), r =>
        {
            Assert.False(r.CacheParts); Assert.Equal("low", r.Effort); Assert.Equal(32000, r.MaxTokens);
            Assert.InRange(r.Parts.OfType<ImagePart>().Count(), 4, ScheduleTiler.MaxTiles);
        });
        Assert.Single(run.Host.Questions, q => q.Text.Contains("WD-1004") && q.Options.Contains("WHITE OAK"));
        var secondRules = FakeClaude.TextOf(run.Claude.Requests[4]);
        Assert.Contains("\"answer\":\"WHITE OAK\"", secondRules);
        // marks the takeoff never names (TL-2000) are sent as excluded
        Assert.Contains("{\"mark\":\"TL-2000\",\"status\":\"excluded\"}", FakeClaude.TextOf(run.Claude.Requests[3]));

        // Gate 2: the list review
        var (gate2, tables) = run.Host.Reviews[1];
        Assert.Contains("materials list", gate2);
        var mat = tables.Single(t => t.Title == "Materials");
        var hw = tables.Single(t => t.Title == "Hardware");
        Assert.Equal(["TAG", "DESC"], mat.Columns);
        Assert.Equal(["TAG", "QTY", "U/M", "DESC", "MAT'L #"], hw.Columns);
        Assert.Equal(["QTY", "MAT'L #"], hw.ReadOnlyColumns);
        int Row(ReviewTable t, string tag) => t.Rows.FindIndex(r => r["TAG"] == tag);
        Assert.Contains("PLEASE SPECIFY", mat.Flags[Row(mat, "UP-01")]);
        Assert.Contains("low confidence", mat.Flags[Row(mat, "MT-1000")]);
        Assert.Contains("PLEASE SPECIFY", hw.Flags[Row(hw, "AHD-01")]);
        Assert.False(mat.Flags.ContainsKey(Row(mat, "WD-1004")));
        Assert.Equal("PLAIN SLICED WHITE OAK - DINESEN INVISIBLE OIL FINISH TMAS", mat.Rows[Row(mat, "WD-1004")]["DESC"]);
        Assert.DoesNotContain(mat.Rows, r => r["TAG"] is "MT-1002" or "PT-1000" or "TL-2000");
        Assert.Contains(mat.Rows, r => r["TAG"] == "MEL-1");       // typicals (Standard)
        Assert.DoesNotContain(mat.Rows, r => r["TAG"] == "PL-1");  // sample finish: All mode only
        Assert.Contains(hw.Rows, r => r["TAG"] == "HW-99");

        // Workbook
        var wb = WorkbookPath(root);
        Assert.Contains(outcome.Outputs, o => o.TargetPath == wb);
        var rows = MaterialsWorkbookReader.Read(new ExcelService(), wb);
        var typ = Typicals.Load();
        Assert.Equal(6 + typ.Materials.Count(m => m.Standard), rows.Count(r => r.Kind == PackageKind.Material));
        Assert.Equal(2 + typ.Hardware.Count, rows.Count(r => r.Kind == PackageKind.Hardware));
        Assert.Equal("WD-1000", rows[0].Tag);
        Assert.Contains(rows, r => r.Tag == "LQ-1000" && r.Desc.EndsWith("(VE-07)"));
        Assert.All(rows.Where(r => r.Kind == PackageKind.Hardware), r => { Assert.Equal("", r.Qty); Assert.Equal("", r.MatlNo); });

        // No AutoCAD: polite stop, nothing in _Assets; cut sheets skipped (no builder)
        Assert.Contains(FinishHardwarePackageTool.NoCadMessage, outcome.Summary);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, @"Drafting\1 Shop CAD Files\_Assets"), "*", SearchOption.AllDirectories));
        Assert.Contains("Cut sheets skipped", outcome.Summary);

        // Log: inputs, gates, usage, output; no "complete" (the host does that)
        Assert.Contains(run.Log.Events, e => e == "input " + TakeoffPdf);
        Assert.Contains(run.Log.Events, e => e == "input " + Narrative);
        Assert.Contains(run.Log.Events, e => e.StartsWith("gate sheets: ") && e.Contains("A701"));
        Assert.Contains(run.Log.Events, e => e.StartsWith("gate list: approved"));
        Assert.Equal(5, run.Log.Events.Count(e => e.StartsWith("usage ")));
        Assert.Contains(run.Log.Events, e => e.StartsWith("output " + wb));
        Assert.DoesNotContain("complete", run.Log.Events);
    }

    [WaccFact]
    public async Task Declining_the_sheet_gate_writes_nothing()
    {
        using var tmp = new TempDir("fhp-decline");
        var root = Path.Combine(tmp.Path, "P");
        var run = NewRun(root);
        run.Host.OnReview = (g, t) => new ReviewResult(false, t);
        var outcome = await run.Tool.RunAsync(run.Ctx);
        Assert.False(outcome.Ok);
        Assert.Empty(run.Claude.Requests);
        Assert.False(File.Exists(WorkbookPath(root)));
    }

    [WaccFact]
    public async Task Cancellation_stops_the_run()
    {
        using var tmp = new TempDir("fhp-cancel");
        var run = NewRun(Path.Combine(tmp.Path, "P"));
        using var cts = new CancellationTokenSource();
        run.Host.OnProgress = m => { if (m.StartsWith("Reading the A70")) cts.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Tool.RunAsync(run.Ctx, cts.Token));
        Assert.DoesNotContain(run.Claude.Requests, r => r.PromptId == MaterialsPrompts.HouseRulesId);
    }

    [Fact]
    public async Task No_AutoCAD_revise_path_saves_the_list_and_stops_politely()
    {
        using var tmp = new TempDir("fhp-nocad");
        var root = Path.Combine(tmp.Path, "P");
        var run = NewRun(root, inputs: new Dictionary<string, string>());
        await SeedWorkbook(run.Ctx, [new(PackageKind.Material, "WD-1", "PLAIN SLICED WHITE OAK - FINISH TMAS")]);
        var outcome = await run.Tool.RunAsync(run.Ctx);
        Assert.True(outcome.Ok, outcome.Summary);
        Assert.Contains(FinishHardwarePackageTool.NoCadMessage, outcome.Summary);
        Assert.Contains(run.Log.Events, e => e.StartsWith("warning " + FinishHardwarePackageTool.NoCadMessage));
        Assert.Empty(run.Claude.Requests);
        Assert.Single(Directory.GetFiles(Path.Combine(root, @"Drafting\6 Materials & Hardware\Archive")));
    }

    [Theory]
    [InlineData("AHD-01", true)]
    [InlineData("ahd-02", true)]
    [InlineData("CH-2", true)]
    [InlineData("HW-04", true)]
    [InlineData("WD-1004", false)]
    [InlineData("BA-1000", false)]
    [InlineData("ASP-01A", false)]
    public void Cabinet_hardware_marks_missing_from_the_takeoff_become_questions(string mark, bool hardware) =>
        Assert.Equal(hardware, FinishHardwarePackageTool.IsCabinetHardwareMark(mark));

    /// <summary>Writes a workbook into the project as if an earlier run made it.</summary>
    private static async Task SeedWorkbook(ToolRunContext ctx, IReadOnlyList<PackageRow> rows)
    {
        var temp = Path.Combine(ctx.WorkFolder, "seed.xlsx");
        using (var t = MaterialsPrompts.OpenTemplate())
            new MaterialsWorkbookWriter().Write(t, MaterialsReview.ToList(rows), new HouseRules(), temp);
        await ctx.Writer.CommitAsync(temp, WorkbookPath(ctx.Project.Root));
    }

    private static void SeedAssets(string root)
    {
        var assets = Path.Combine(root, @"Drafting\1 Shop CAD Files\_Assets");
        Directory.CreateDirectory(Path.Combine(assets, "Finishes"));
        Directory.CreateDirectory(Path.Combine(assets, "Hardware"));
        File.WriteAllText(Path.Combine(assets, "Finish Schedule.dwg"), "finish schedule");
        File.WriteAllText(Path.Combine(assets, "Hardware Schedule.dwg"), "hardware schedule");
        File.WriteAllText(Path.Combine(assets, @"Finishes\_Template Finish Schedule Entry.dwg"), "tpl");
        File.WriteAllText(Path.Combine(assets, @"Hardware\_Template Hardware Schedule Entry.dwg"), "tpl");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Revision_rebuilds_only_changed_entries_and_archives_removed_ones(bool archiveCapable)
    {
        using var tmp = new TempDir("fhp-rev");
        var root = Path.Combine(tmp.Path, "P");
        var cad = new FakeCadRunner();
        var writer = archiveCapable ? (ISafeFileWriter)new ArchivingWriter() : new NonArchivingWriter();
        var cuts = new FakeCutSheets();
        SeedAssets(root);
        PackageRow[] before =
        [
            new(PackageKind.Material, "WD-1", "PLAIN SLICED WHITE OAK - FINISH TMAS"),
            new(PackageKind.Material, "PL-1", "WILSONART D427-60 LINEN MATTE"),
            new(PackageKind.Material, "MT-1", "STAINLESS STEEL - #4 BRUSHED FINISH"),
            new(PackageKind.Hardware, "HW-01", "BERENSON 6131-2SC-P WIRE PULL - 96MM CTC - SATIN CHROME", "EA", "12", "M-100200"),
            new(PackageKind.Hardware, "HW-02", "HETTICH 9071226 SENSYS SOFT-CLOSE HINGE - NICKEL PLATED", "EA"),
        ];

        // First pass: a fresh CAD build from the seeded list (revise without edits builds the missing entries).
        var first = NewRun(root, cad, writer, new Dictionary<string, string>(), cuts, "first");
        await SeedWorkbook(first.Ctx, before);
        Assert.True((await first.Tool.RunAsync(first.Ctx)).Ok);
        var finishes = Path.Combine(root, @"Drafting\1 Shop CAD Files\_Assets\Finishes");
        var hardware = Path.Combine(root, @"Drafting\1 Shop CAD Files\_Assets\Hardware");
        Assert.Equal(3, SchedulePopulator.EntryFiles(finishes).Count);
        Assert.Equal(2, SchedulePopulator.EntryFiles(hardware).Count);
        Assert.Contains("HW-01", File.ReadAllText(SchedulePopulator.EntryFiles(hardware)[0]));
        Assert.Contains("M-100200", File.ReadAllText(SchedulePopulator.EntryFiles(hardware)[0])); // MAT'L # -> M-CODE
        Assert.Empty(cuts.Items); // revise without edits: no changed rows, so no cut sheets
        var wd1 = Path.Combine(finishes, "WD-1 PLAIN SLICED WHITE OAK - FINISH TMAS.dwg");
        var wd1Time = File.GetLastWriteTimeUtc(wd1);
        cad.Scripts.Clear();
        cuts.Items.Clear();

        // Second pass: change MT-1, remove PL-1, add GL-1; try to edit HW-01's read-only MAT'L #.
        var run = NewRun(root, cad, writer, new Dictionary<string, string>(), cuts, "second");
        run.Host.OnReview = (gate, tables) =>
        {
            var m = tables.Single(t => t.Title == "Materials");
            m.Rows.RemoveAll(r => r["TAG"] == "PL-1");
            m.Rows.Single(r => r["TAG"] == "MT-1")["DESC"] = "STAINLESS STEEL - #8 MIRROR FINISH";
            m.Rows.Add(new() { ["TAG"] = "GL-1", ["DESC"] = "TEMPERED GLASS - GLOSS - 1/8\"" });
            tables.Single(t => t.Title == "Hardware").Rows.Single(r => r["TAG"] == "HW-01")["MAT'L #"] = "HACKED";
            return new ReviewResult(true, tables);
        };
        var outcome = await run.Tool.RunAsync(run.Ctx);
        output.WriteLine(outcome.Summary);
        Assert.True(outcome.Ok, outcome.Summary);
        Assert.Contains("1 added, 1 changed, 1 removed, 3 unchanged", outcome.Summary);
        Assert.Contains(run.Log.Events, e => e == "gate diff: 1 added, 1 changed, 1 removed, 3 unchanged");

        // only the changed + added finish entries were built; hardware untouched
        var entryScripts = cad.Scripts.Where(s => s.Contains("_.SAVEAS")).ToList();
        Assert.Single(entryScripts);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(entryScripts[0], "_.SAVEAS").Count);
        Assert.Equal(2, cad.Scripts.Count(s => s.Contains("-XREF")));
        var names = SchedulePopulator.EntryFiles(finishes).Select(Path.GetFileName).ToList();
        Assert.Contains("MT-1 STAINLESS STEEL - #8 MIRROR FINISH.dwg", names);
        Assert.Contains("GL-1 TEMPERED GLASS - GLOSS - 1-8IN.dwg", names);
        Assert.Equal(wd1Time, File.GetLastWriteTimeUtc(wd1)); // unchanged row: not rebuilt
        var finishScript = cad.Scripts.First(s => s.Contains("-XREF") && s.Contains("Finishes"));
        Assert.DoesNotContain("PL-1 ", finishScript);       // removed: never XREF'd again
        Assert.DoesNotContain("#4 BRUSHED", finishScript);  // superseded MT-1 name
        if (archiveCapable)
        {
            Assert.Equal(3, names.Count);
            var archived = Directory.GetFiles(Path.Combine(finishes, "Archive")).Select(Path.GetFileName).ToList();
            Assert.Contains(archived, a => a!.StartsWith("PL-1 WILSONART"));
            Assert.Contains(archived, a => a!.StartsWith("MT-1 STAINLESS STEEL - #4"));
        }
        else
        {
            Assert.Equal(5, names.Count); // left in place, out of the schedule, reported
            Assert.Equal(2, run.Log.Events.Count(e => e.StartsWith("warning \"") && e.Contains("no longer on the list")));
        }
        // schedules were committed with the old ones archived
        Assert.Contains(outcome.Outputs, o => o.TargetPath.EndsWith("Finish Schedule.dwg") && o.ArchivedTo != null);

        // cut sheets only for the changed / added rows
        Assert.Equal(["MT-1", "GL-1"], cuts.Items.Select(i => i.Tag).OrderByDescending(t => t));
        // MAT'L # and QTY survive the rewrite; the edit to the read-only column is ignored
        var after = MaterialsWorkbookReader.Read(new ExcelService(), WorkbookPath(root));
        var hw01 = after.Single(r => r.Tag == "HW-01");
        Assert.Equal("M-100200", hw01.MatlNo);
        Assert.Equal("12", hw01.Qty);
        Assert.DoesNotContain(after, r => r.Tag == "PL-1");
    }

    [Fact]
    public void Diff_by_kind_and_tag()
    {
        PackageRow[] a = [new(PackageKind.Material, "A-1", "X"), new(PackageKind.Material, "A-2", "Y"), new(PackageKind.Hardware, "A-1", "Z", "EA")];
        PackageRow[] b = [new(PackageKind.Material, "a-1", "x"), new(PackageKind.Material, "A-3", "Y"), new(PackageKind.Hardware, "A-1", "Z", "PR")];
        var d = MaterialsDiff.Compare(a, b);
        Assert.Single(d.Unchanged);                         // case and spacing don't count as a change
        Assert.Equal("A-3", Assert.Single(d.Added).Tag);
        Assert.Equal("A-2", Assert.Single(d.Removed).Tag);
        Assert.Equal(PackageKind.Hardware, Assert.Single(d.Changed).New.Kind); // U/M changed
    }

    [Fact]
    public void Typicals_port_matches_add_typicals_ps1()
    {
        var t = Typicals.Load();
        Assert.Equal(8, t.Materials.Count(m => m.Standard));
        Assert.Contains(t.Hardware, h => h.Tag == "HW-99");
        Assert.DoesNotContain(t.Materials.Concat<object>(t.Hardware), x => x.ToString()!.Contains("TBD"));

        PackageRow[] arch = [new(PackageKind.Material, "WD-1004", "X"), new(PackageKind.Material, "mel-1", "OWN MELAMINE"), new(PackageKind.Hardware, "HW-01", "OWN PULL", "EA")];
        var (std, m1, h1) = Typicals.Add(arch);
        Assert.Equal(7, m1);                                 // MEL-1 already there (any case)
        Assert.Equal(t.Hardware.Count - 1, h1);              // HW-01 already there
        Assert.Equal("OWN MELAMINE", std.Single(r => r.Tag.Equals("MEL-1", StringComparison.OrdinalIgnoreCase)).Desc);
        Assert.Equal(["WD-1004", "mel-1", "MEL-2"], std.Take(3).Select(r => r.Tag)); // appended below the arch rows
        Assert.DoesNotContain(std, r => r.Tag == "PL-1");

        var (all, m2, _) = Typicals.Add(arch, Typicals.All);
        Assert.Equal(t.Materials.Count - 1, m2);
        Assert.Contains(all, r => r.Tag == "PL-1" && r.Kind == PackageKind.Material);
        Assert.Contains(all, r => r.Tag == "HW-04" && r.Um == "EA");
        Assert.All(all.Where(r => r.Kind == PackageKind.Hardware), r => Assert.Equal("", r.MatlNo));
    }

    [Theory]
    [InlineData("KNAPE & VOGT 8450FM 100LB SIDE-MOUNT SOFT-CLOSE DRAWER SLIDE - 22\" - BRIGHT ZINC", "KNAPE & VOGT", "8450FM", "BRIGHT ZINC", "Hardware")]
    [InlineData("GOVEE H5075 HYGROMETER - THERMOMETER - WHITE-BLACK", "GOVEE", "H5075", "WHITE-BLACK", "Appliance")]
    [InlineData("PRE-FINISHED BALTIC BIRCH VENEER PLYWOOD DRAWER BOX", CutSheetItems.ShopMfr, "", "", "Hardware")]
    [InlineData("ELKAY LRAD1316 BAR SINK - STAINLESS", "ELKAY", "LRAD1316", "STAINLESS", "Plumbing")]
    public void Cut_sheet_items_split_and_categories(string desc, string mfr, string model, string finish, string hwCategory)
    {
        var (_, m, mo, f) = CutSheetItems.Split(desc);
        Assert.Equal(mfr, m);
        Assert.Equal(model, mo);
        Assert.Equal(finish, f);
        Assert.Equal(hwCategory, CutSheetItems.CategoryOf(new PackageRow(PackageKind.Hardware, "HW-1", desc, "EA")));
        Assert.Equal("Material", CutSheetItems.CategoryOf(new PackageRow(PackageKind.Material, "X-1", desc)));
    }

    [Fact]
    public void Prompt_registry_has_the_takeoff_scope_prompt_and_its_schema_fits_the_parser()
    {
        var p = PromptRegistry.Default.Get(ScopePrompts.ReadTakeoffScopeId);
        Assert.Equal("1", p.Version);
        Assert.Equal("standard", p.Tier);
        Assert.Contains(ScopePrompts.ReadTakeoffScopeId, PromptRegistry.Default.Ids);
        Assert.Contains("TAKEOFF KEY", p.System);
        Assert.True(JsonSchemaValidator.IsValid(WaccCanned.Scope, p.JsonSchema));
        Assert.False(JsonSchemaValidator.IsValid("""{"marks":[{"mark":"X-1","status":"maybe","evidence":""}],"ve_substitutions":[],"notes":[]}""", p.JsonSchema));

        var req = ScopePrompts.ReadTakeoffScope([(new byte[] { 1 }, "takeoff page 1")], "WD-1004 used at");
        Assert.Equal(ScopePrompts.ReadTakeoffScopeId, req.PromptId);
        Assert.Single(req.Parts.OfType<ImagePart>());

        var parsed = ScopePrompts.Parse("""
            {"marks":[{"mark":"wd-1","status":"in_scope","evidence":"a"},{"mark":"WD-1","status":"excluded","evidence":"b"},
                      {"mark":"PT-1","status":"by_others","evidence":"c"}],
             "ve_substitutions":[{"mark":"lq-1","product":"P","ve_number":"VE-1"}],"notes":[]}
            """).ToDecisions();
        Assert.Equal(ScopeStatus.Unknown, parsed.Status["WD-1"]); // two pages disagree: a conflict
        Assert.Equal(ScopeStatus.ByOthers, parsed.Status["PT-1"]);
        Assert.Equal("LQ-1", parsed.VeSubstitutions[0].Mark);
    }

    [Fact]
    public async Task ClaudeClient_sends_effort_and_reports_cache_usage()
    {
        var h = new Toolbox.Tests.Claude.FakeAnthropicHandler()
            .EnqueueMessage("""{"marks":[],"ve_substitutions":[],"notes":[]}""", input: 100, output: 50, cacheWrite: 2000, cacheRead: 3000);
        using var c = new ClaudeClient(() => "sk-test", handler: h, options: new ClaudeClientOptions { MaxRetries = 0, RefusalFallbacks = false });
        var p = PromptRegistry.Default.Get(ScopePrompts.ReadTakeoffScopeId);
        var r = await c.AskAsync(p.ToRequest([new TextPart("x")]) with { Effort = "High" });
        Assert.Contains("\"effort\":\"high\"", h.Bodies[0]);
        Assert.Equal(3000, r.Usage.CacheReadTokens);
        Assert.Equal(2000, r.Usage.CacheWriteTokens);
        Assert.Equal(5100, r.Usage.InputTokens);
        Assert.Equal(0, r.Usage.WebSearches);
    }
}
