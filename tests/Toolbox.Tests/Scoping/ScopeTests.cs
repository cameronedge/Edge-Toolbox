using ClosedXML.Excel;
using Toolbox.App.ViewModels;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents.Excel;
using Toolbox.Tests.Core;
using Toolbox.Tests.DoorSchedule;
using Toolbox.Tests.Materials;
using Toolbox.Tools.DoorSchedule;
using Toolbox.Tools.Materials;
using Toolbox.Tools.Narrative;
using Toolbox.Tools.Scope;

namespace Toolbox.Tests.Scoping;

/// <summary>scope.json, the narrative parser, allow-list requests, the safety-net sheet, a scoped fake run and the panel.</summary>
public sealed class ScopeTests
{
    private static NarrativeLine Line(string text, string area = "") =>
        new(1, "U-01", null, text, null, "", "", [], [], [], "", "", area, "", "", "");

    // ------------------------------------------------------------------ narrative parsing

    [Fact]
    public void Narrative_clauses_give_tags_sets_doors_counts_and_exclusions()
    {
        var s = new ProjectScope();
        NarrativeScope.AddLine(s, Line("WD-1004 Shaker Base Cabinets, MT-1001/1003 trim (32) doors with hardware sets #1 and #2, Door 223B"));
        NarrativeScope.AddLine(s, Line("WC-1005 Not Included on Doors; VE-01 deduct $1,200; ASI-3 revised"));
        NarrativeScope.AddLine(s, Line("Base cabinets by others: P-12"));
        NarrativeScope.AddLine(s, Line("Casing", area: "201 / 202A"));

        Assert.Equal(["MT-1001", "MT-1003", "WD-1004"], s.InScope(ScopeKind.Tag).Order().ToArray());
        Assert.Equal(ScopeItemStatus.Excluded, s.Find(ScopeKind.Tag, "WC-1005")!.Status);
        Assert.Equal(ScopeItemStatus.ByOthers, s.Find(ScopeKind.Tag, "P-12")!.Status);
        Assert.Null(s.Find(ScopeKind.Tag, "VE-01"));   // change / VE numbers are not tags
        Assert.Null(s.Find(ScopeKind.Tag, "ASI-3"));
        Assert.Equal(["1", "2"], s.InScope(ScopeKind.HardwareSet).Order().ToArray());
        Assert.Equal(["223B"], s.InScope(ScopeKind.Door).ToArray());
        Assert.Equal(32, s.CountOf(ScopeKind.Door));
        Assert.Equal(["201", "202A"], s.InScope(ScopeKind.Room).Order().ToArray());
        Assert.DoesNotContain(s.Items, i => i.Evidence.Contains('$'));   // prices never kept
    }

    [Fact]
    public void A_count_line_with_no_doors_word_is_read_fast()
    {
        // the line that once backtracked for minutes
        var s = new ProjectScope();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        NarrativeScope.AddLine(s, Line("Added Detail - Flat Jambs stock at Pass through openings at Unit NKK (5) Each and NQQ (3) Each - Pre-primed 3/4\" x  5\" (Priced with Poplar for solid wood per plans)"));
        Assert.True(sw.ElapsedMilliseconds < 2000, $"{sw.ElapsedMilliseconds} ms");
        Assert.Null(s.CountOf(ScopeKind.Door));
    }

    [Fact]
    public void In_scope_wins_and_a_user_item_is_never_replaced()
    {
        var s = new ProjectScope();
        NarrativeScope.AddLine(s, Line("WC-1005 not included"));
        NarrativeScope.AddLine(s, Line("WC-1005 at the lobby"));
        Assert.True(s.Find(ScopeKind.Tag, "WC-1005")!.InScope);
        s.Set(new ScopeItem(ScopeKind.Tag, "WC-1005", ScopeItemStatus.Excluded, ScopeSource.User));
        s.Set(new ScopeItem(ScopeKind.Tag, "WC-1005", ScopeItemStatus.InScope, ScopeSource.Takeoff));
        Assert.Equal(ScopeSource.User, s.Find(ScopeKind.Tag, "WC-1005")!.Source);
        Assert.Equal("1", ProjectScope.Normalize(ScopeKind.HardwareSet, "#01"));
    }

    // ------------------------------------------------------------------ scope.json

    [Fact]
    public async Task Scope_json_saves_through_the_safe_writer_loads_and_archives_the_old_copy()
    {
        using var tmp = new TempDir("scope-json");
        var project = new ProjectContext(tmp.Combine("P"));
        project.EnsureStandardFolders();
        Assert.Null(ScopeStore.Load(project));

        var s = new ProjectScope { Project = "P" };
        s.Set(new ScopeItem(ScopeKind.Door, "223b", ScopeItemStatus.InScope, ScopeSource.Narrative, "U-01: Door 223B"));
        s.Counts.Add(new ScopeCount(ScopeKind.Door, 32, "U-01"));
        s.Confirm(ScopeDomain.Doors, "tester");
        var writer = new SafeFileWriter(() => new DateTime(2026, 12, 18, 9, 0, 0));
        await ScopeStore.SaveAsync(project, writer, s);

        var path = ScopeStore.PathFor(project);
        Assert.StartsWith(project.PathOf(FolderStandard.ToolboxData), path);
        Assert.Contains("\"InScope\"", File.ReadAllText(path));              // enums as names
        var back = ScopeStore.LoadConfirmed(project, ScopeDomain.Doors)!;
        Assert.Equal("223B", back.Items.Single().Key);
        Assert.Equal(32, back.CountOf(ScopeKind.Door));
        Assert.Null(ScopeStore.LoadConfirmed(project, ScopeDomain.Finish));  // confirmed per schedule
        Assert.Null(ScopeOptions.Confirmed(project, null, ScopeDomain.Doors)); // not used unless the run asks for it
        Assert.NotNull(ScopeOptions.Confirmed(project, new Dictionary<string, string> { [ScopeOptions.Key] = ScopeOptions.UseSaved }, ScopeDomain.Doors));

        back.Set(new ScopeItem(ScopeKind.Door, "224A", ScopeItemStatus.InScope, ScopeSource.User));
        await ScopeStore.SaveAsync(project, new SafeFileWriter(() => new DateTime(2026, 12, 18, 10, 0, 0)), back);
        var archived = Directory.GetFiles(Path.Combine(Path.GetDirectoryName(path)!, SafeFileWriter.ArchiveFolderName), "scope*.json");
        Assert.Single(archived);
        Assert.DoesNotContain("224A", File.ReadAllText(archived[0]));
        Assert.Equal(2, ScopeStore.Load(project)!.Items.Count);

        File.WriteAllText(path, "{ not json");
        Assert.Null(ScopeStore.Load(project));
    }

    // ------------------------------------------------------------------ allow-list requests

    private static readonly IReadOnlyList<(byte[] Png, string Label)> Tiles = [(FakePdfDoc.Png, "sheet A10.00 tile r0 c0")];

    [Fact]
    public void Allow_list_requests_use_the_new_versions_and_unscoped_requests_are_unchanged()
    {
        var plain = DoorPrompts.ExtractDoorSchedule(Tiles, "A10.00", "TEXT", [], 20);
        var scoped = DoorPrompts.ExtractDoorSchedule(Tiles, "A10.00", "TEXT", ["201A"], 20, allow: ["223B", "201A", "1000"]);
        Assert.Equal("3", plain.PromptVersion);
        Assert.Equal("4", scoped.PromptVersion);
        Assert.Equal((plain.Tier, plain.Effort, plain.MaxTokens, plain.CacheParts, plain.JsonSchema), (scoped.Tier, scoped.Effort, scoped.MaxTokens, scoped.CacheParts, scoped.JsonSchema));
        Assert.DoesNotContain("ALLOW-LIST", FakeClaude.TextOf(plain));
        Assert.Equal("These 1 tiles cover sheet A10.00.\n\nVECTOR TEXT OF THE SHEET (may be garbled; the images win):\nTEXT\n\nTHIS ANSWER: Return at most 20 openings. " +
                     "No openings have been read from this sheet yet. Set more to true if openings remain after this answer.", FakeClaude.TextOf(plain));
        var text = FakeClaude.TextOf(scoped);
        Assert.Contains("ALLOW-LIST (door numbers in Edge's scope, 3): 201A, 223B, 1000", text);
        Assert.Contains("Return at most 20 allowed openings", text);
        Assert.Contains("ALLOW-LIST", scoped.System);

        var sets = DoorPrompts.ExtractHardwareSets(Tiles, "A10.00", "TEXT", [], 10, allow: ["2", "1"]);
        Assert.Equal("4", sets.PromptVersion);
        Assert.Contains("ALLOW-LIST (hardware set numbers in Edge's scope, 2): 1, 2", FakeClaude.TextOf(sets));
        Assert.Equal("3", DoorPrompts.ExtractHardwareSets(Tiles, "A10.00", "TEXT", [], 10).PromptVersion);

        var finish = MaterialsPrompts.ExtractFinishSchedule(Tiles, "A701");
        var finishScoped = MaterialsPrompts.ExtractFinishSchedule(Tiles, "A701", allow: ["WD-1004", "MT-1000"]);
        Assert.Equal(("2", "3"), (finish.PromptVersion, finishScoped.PromptVersion));
        Assert.Equal("These 1 tiles cover the finish schedule table on sheet A701. Return every schedule entry as a row.", FakeClaude.TextOf(finish));
        Assert.Contains("ALLOW-LIST (tags in Edge's scope, 2): MT-1000, WD-1004", FakeClaude.TextOf(finishScoped));
        Assert.Equal((finish.Tier, finish.Effort, finish.MaxTokens), (finishScoped.Tier, finishScoped.Effort, finishScoped.MaxTokens));
    }

    // ------------------------------------------------------------------ safety net

    [Fact]
    public void Out_of_scope_sheet_lists_both_groups_and_is_skipped_when_empty()
    {
        using var tmp = new TempDir("scope-sheet");
        var path = tmp.Combine("w.xlsx");
        using (var wb = new XLWorkbook()) { wb.AddWorksheet("Materials"); wb.SaveAs(path); }
        ScopeNoteSheet.Append(path, []);
        using (var wb = new XLWorkbook(path)) Assert.False(wb.Worksheets.Contains(ScopeNoteSheet.DefaultName));

        var inv = new ScheduleInventory();
        inv.Tags["WD-1004"] = "A701"; inv.Tags["WC-1005"] = "A701"; inv.Tags["TL-2000"] = "A701";
        var scope = new ProjectScope();
        scope.Set(new ScopeItem(ScopeKind.Tag, "WD-1004", ScopeItemStatus.InScope, ScopeSource.Narrative));
        scope.Set(new ScopeItem(ScopeKind.Tag, "WC-1005", ScopeItemStatus.Excluded, ScopeSource.Narrative, "U-01: WC-1005 Not Included"));
        scope.Set(new ScopeItem(ScopeKind.Tag, "MT-1000", ScopeItemStatus.InScope, ScopeSource.Narrative));
        var entries = OutOfScope.From(ScopeBuilder.Against(ScopeDomain.Finish, scope, inv));
        ScopeNoteSheet.Append(path, OutOfScope.Rows(entries));

        var rows = ScopeNoteSheet.Read(path);
        Assert.Contains(rows, r => r.Group == OutOfScope.NotInScopeGroup && r.Item == "WC-1005" && r.Sheet == "A701");
        Assert.Contains(rows, r => r.Group == OutOfScope.NotInScopeGroup && r.Item == "TL-2000");
        Assert.Contains(rows, r => r.Group == OutOfScope.NotFoundGroup && r.Item == "MT-1000");
        Assert.DoesNotContain(rows, r => r.Item == "WD-1004");
        using (var wb = new XLWorkbook(path)) Assert.True(wb.Worksheets.Contains("Materials")); // the template sheets are untouched
    }

    [Fact]
    public async Task A_scoped_fake_run_reads_only_the_allow_list_checks_scope_locally_and_lists_the_rest()
    {
        using var tmp = new TempDir("scope-run");
        var root = Path.Combine(tmp.Path, "The Golden Hotel - Guestrooms L2-L4");
        var run = DoorScheduleToolTests.NewRun(root, scope: false);
        var allow = new[] { "201A", "201B", "223B" };
        var scope = new ProjectScope();
        foreach (var d in allow) scope.Set(new ScopeItem(ScopeKind.Door, d, ScopeItemStatus.InScope, ScopeSource.User));
        scope.Confirm(ScopeDomain.Doors);
        await ScopeStore.SaveAsync(run.Ctx.Project, new SafeFileWriter(), scope);
        var c = run.Ctx;
        var ctx = new Toolbox.Tools.ToolRunContext
        {
            Project = c.Project, Inputs = c.Inputs, Host = c.Host, Log = c.Log, Writer = c.Writer, WorkFolder = c.WorkFolder,
            Options = new Dictionary<string, string>(c.Options) { [ScopeOptions.Key] = ScopeOptions.UseSaved },
        };

        var outcome = await run.Tool.RunAsync(ctx);
        Assert.True(outcome.Ok, outcome.Summary);
        var doorReqs = run.Claude.Requests.Where(r => r.PromptId == DoorPrompts.ExtractDoorsId).ToList();
        Assert.NotEmpty(doorReqs);
        Assert.All(doorReqs, r => { Assert.Equal("4", r.PromptVersion); Assert.Contains("ALLOW-LIST (door numbers in Edge's scope, 3): 201A, 201B, 223B", FakeClaude.TextOf(r)); });
        Assert.DoesNotContain(run.Claude.Requests, r => r.PromptId == DoorPrompts.ScopeId);   // no scope lines to read: checked locally
        Assert.Contains("Scoped run", outcome.Summary);

        var book = Directory.GetFiles(Path.Combine(root, @"Drafting\8 Narratives"), "*Door Schedule.xlsx").Single();
        var rows = ScopeNoteSheet.Read(book);
        Assert.Contains(rows, r => r.Group == OutOfScope.NotInScopeGroup && r.Item == "200A");
        Assert.DoesNotContain(rows, r => allow.Contains(r.Item));
        Assert.True(rows.Count(r => r.Kind == "Door") >= run.Golden.Doors.Count - allow.Length);
    }

    // ------------------------------------------------------------------ the panel

    private static ScopeProposal Proposal()
    {
        var inv = new ScheduleInventory();
        foreach (var d in new[] { "200A", "201A", "201B" }) inv.Doors[d] = "A10.00";
        inv.Sets["1"] = "A10.00"; inv.Sets["2"] = "A10.00";
        var scope = new ProjectScope();
        scope.Set(new ScopeItem(ScopeKind.Door, "201A", ScopeItemStatus.InScope, ScopeSource.Narrative, "U-01: Door 201A"));
        scope.Set(new ScopeItem(ScopeKind.Door, "201B", ScopeItemStatus.InScope, ScopeSource.Schedule));
        scope.Set(new ScopeItem(ScopeKind.HardwareSet, "1", ScopeItemStatus.InScope, ScopeSource.Narrative));
        scope.Set(new ScopeItem(ScopeKind.HardwareSet, "3", ScopeItemStatus.InScope, ScopeSource.Narrative));
        scope.Set(new ScopeItem(ScopeKind.WorkOrder, "U-01", ScopeItemStatus.InScope, ScopeSource.Narrative));
        return new ScopeProposal { Domain = ScopeDomain.Doors, Scope = scope, Inventory = inv };
    }

    [Fact]
    public async Task Panel_ticks_lists_the_differences_adds_items_and_confirm_saves_the_scope()
    {
        using var tmp = new TempDir("scope-panel");
        var project = new ProjectContext(tmp.Combine("P"));
        project.EnsureStandardFolders();
        var vm = new ScopePanelViewModel(ScopeDomain.Doors, new SafeFileWriter()) { Project = project };
        int changed = 0;
        vm.ScopeChanged += (_, _) => changed++;
        vm.Show(Proposal());

        Assert.Equal(["Doors", "Hardware sets"], vm.Groups.Select(g => g.Title).ToArray());
        var doors = vm.Groups[0];
        Assert.Equal(["200A", "201A", "201B"], doors.Items.Select(i => i.Key).ToArray());
        Assert.Equal("2 of 3 in scope", doors.CountText);
        Assert.Equal("narrative", doors.Items[1].SourceText);
        Assert.Equal(["Doors: 200A", "Hardware sets: 2"], vm.NotInScope.ToArray());
        Assert.Equal(["Hardware sets: 3"], vm.NotFound.ToArray());
        Assert.False(vm.IsConfirmed);
        Assert.Empty(vm.Options);

        doors.Items[2].IsChecked = false;                    // 201B out
        Assert.Equal("you", doors.Items[2].SourceText);
        vm.NewItemKind = "Door";
        vm.NewItemText = "224A, 200a";
        vm.AddItemCommand.Execute(null);
        Assert.Equal(["200A", "201A", "201B", "224A"], doors.Items.Select(i => i.Key).ToArray());
        Assert.True(doors.Items[0].IsChecked);
        Assert.Contains("Doors: 224A", vm.NotFound);
        Assert.Contains("Doors: 201B", vm.NotInScope);

        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.Null(vm.Error);
        Assert.True(vm.IsConfirmed);
        Assert.True(vm.UseSaved);
        Assert.True(changed > 0);
        Assert.Equal(ScopeOptions.UseSaved, vm.Options[ScopeOptions.Key]);
        Assert.DoesNotContain("(", vm.StatusText);

        var saved = ScopeStore.LoadConfirmed(project, ScopeDomain.Doors)!;
        Assert.Equal(["200A", "201A", "224A"], saved.InScope(ScopeKind.Door).Order().ToArray());
        var out201B = saved.Find(ScopeKind.Door, "201B")!;
        Assert.Equal((ScopeItemStatus.Excluded, ScopeSource.User), (out201B.Status, out201B.Source));
        Assert.Equal(ScopeSource.Narrative, saved.Find(ScopeKind.Door, "201A")!.Source);
        Assert.NotNull(saved.Find(ScopeKind.WorkOrder, "U-01"));       // items the panel doesn't show are kept

        // a change after confirming asks for a new confirm and stops using the saved scope
        vm.Groups[1].Items[0].IsChecked = false;
        Assert.False(vm.IsConfirmed);
        Assert.Empty(vm.Options);
    }

    [Fact]
    public void Panel_without_a_project_or_proposal_does_nothing()
    {
        var vm = new ScopePanelViewModel(ScopeDomain.Finish, new SafeFileWriter());
        Assert.Equal(["Tag"], vm.KindOptions);
        vm.AddItemCommand.Execute(null);
        vm.Show(null);
        Assert.False(vm.HasProposal);
        Assert.Empty(vm.Options);
    }
}

/// <summary>A tool with a Scope panel: proposes doors 1-3 and estimates less when the run uses the saved scope.</summary>
public sealed class FakeScopedTool : Toolbox.Tools.ITool, Toolbox.Tools.ICostEstimator, IScopeAware
{
    public Toolbox.Tools.ToolInfo Info { get; } = new("fake-scoped", Toolbox.Tools.Department.Engineering, "Test", "Fake scoped tool", "", "", false, []);
    public ScopeDomain ScopeDomain => ScopeDomain.Doors;
    public IReadOnlyDictionary<string, string>? LastRunOptions { get; private set; }

    public Task<ScopeProposal?> ProposeScopeAsync(Toolbox.Tools.CostEstimateContext ctx, CancellationToken ct = default)
    {
        var inv = new ScheduleInventory();
        foreach (var d in new[] { "1", "2", "3" }) inv.Doors["10" + d] = "A1";
        var scope = ScopeStore.Load(ctx.Project) ?? new ProjectScope();
        if (scope.Items.Count == 0) scope.Set(new ScopeItem(ScopeKind.Door, "101", ScopeItemStatus.InScope, ScopeSource.Narrative));
        return Task.FromResult<ScopeProposal?>(new ScopeProposal { Domain = ScopeDomain.Doors, Scope = scope, Inventory = inv });
    }

    public Task<CostEstimate?> EstimateCostAsync(Toolbox.Tools.CostEstimateContext ctx, CancellationToken ct = default)
    {
        bool scoped = ScopeOptions.Confirmed(ctx.Project, ctx.Options, ScopeDomain.Doors) is not null;
        return Task.FromResult<CostEstimate?>(new CostEstimate([new CostStep
        {
            Name = "Door schedule", Focus = "reading the schedule", Model = "claude-opus-5-5", Images = scoped ? 4 : 16, ImageUnit = "drawing sections", UpperUsd = scoped ? 1.00m : 4.00m,
        }]) { Scoped = scoped });
    }

    public Task<Toolbox.Tools.ToolOutcome> RunAsync(Toolbox.Tools.ToolRunContext ctx, CancellationToken ct = default)
    {
        LastRunOptions = ctx.Options;
        return Task.FromResult(new Toolbox.Tools.ToolOutcome(true, "ok", []));
    }
}
