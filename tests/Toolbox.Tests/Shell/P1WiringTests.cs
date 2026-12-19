using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Toolbox.App;
using Toolbox.App.Services;
using Toolbox.App.Stubs;
using Toolbox.App.ViewModels;
using Toolbox.App.ViewModels.Admin;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Tests.Core;
using Toolbox.Tools;
using Toolbox.Tools.CutSheets;
using Toolbox.Tools.Narrative;
using Toolbox.Tools.Prompts;

namespace Toolbox.Tests.Shell;

// ---- test doubles (public so discovery can see them) ----

public sealed class FakeDoorScheduleTool : ITool
{
    public ToolInfo Info { get; } = new(ToolIds.DoorSchedule, Department.Engineering, "Schedules", "Door Schedule (real)",
        "test", "door", false, []);
    public Task<ToolOutcome> RunAsync(ToolRunContext ctx, CancellationToken ct = default) =>
        Task.FromResult(new ToolOutcome(true, "ok", []));
}

/// <summary>A tool with constructor dependencies, created by ActivatorUtilities.</summary>
public sealed class FakeNeedsServicesTool(IClaudeClient claude, IPdfService pdf, NarrativeReader narrative) : ITool
{
    public IClaudeClient Claude { get; } = claude;
    public IPdfService Pdf { get; } = pdf;
    public NarrativeReader Narrative { get; } = narrative;
    public ToolInfo Info { get; } = new("fake-extra", Department.Engineering, "Test", "Extra", "test", "tool", false, []);
    public Task<ToolOutcome> RunAsync(ToolRunContext ctx, CancellationToken ct = default) =>
        Task.FromResult(new ToolOutcome(true, "ok", []));
}

public abstract class FakeAbstractTool : ITool
{
    public abstract ToolInfo Info { get; }
    public Task<ToolOutcome> RunAsync(ToolRunContext ctx, CancellationToken ct = default) => throw new NotSupportedException();
}

internal sealed class FakeKeys(string? key) : IKeyStore
{
    public string? GetApiKey() => key;
    public void SetApiKey(string k) { }
    public void ClearApiKey() { }
    public string KeySource { get; set; } = "company";
}

internal sealed class FakeClaude(Func<ClaudeRequest, ClaudeResult> answer) : IClaudeClient
{
    public ClaudeRequest? Last { get; private set; }
    public Task<ClaudeResult> AskAsync(ClaudeRequest request, CancellationToken ct = default)
    {
        Last = request;
        return Task.FromResult(answer(request));
    }
}

internal sealed class NullAdminLog : IAdminLog
{
    public List<string> Actions { get; } = [];
    public void Record(string action, string? project = null, string? detail = null) => Actions.Add(action);
}

public class P1WiringTests
{
    private static string Project(TempDir d, string name)
    {
        var root = d.Combine(name);
        Directory.CreateDirectory(Path.Combine(root, "Drafting"));
        return root;
    }

    // ---- DI + discovery ----

    [Fact]
    public void DI_resolves_every_registered_tool_and_service()
    {
        using var d = new TempDir("di");
        using var sp = AppServices.Build(new JsonSettingsStore(d.Path));
        var catalog = sp.GetRequiredService<ToolCatalog>();
        Assert.Empty(catalog.Errors);
        foreach (var id in new[] { ToolIds.FinishHardwarePackage, ToolIds.DoorSchedule, ToolIds.ShopDrawingReview,
                                   ToolIds.WoPackageBuilder, ToolIds.DrawingHyperlinker })
            Assert.Single(catalog.Tools, t => t.Info.Id == id);
        Assert.Equal(catalog.Tools.Count, catalog.Tools.Select(t => t.Info.Id).Distinct().Count());
#if DEBUG
        Assert.Contains(catalog.Tools, t => t.Info.Id == ToolIds.Demo);
#endif
        // Every discovered (real) tool type resolves on its own as well.
        foreach (var t in ToolCatalog.Discover<ITool>(typeof(ITool).Assembly))
            Assert.NotNull(sp.GetRequiredService(t));

        Assert.NotNull(sp.GetRequiredService<IPdfService>());
        Assert.NotNull(sp.GetRequiredService<IPdfMarkupWriter>());
        Assert.NotNull(sp.GetRequiredService<IPdfLinkWriter>());
        Assert.NotNull(sp.GetRequiredService<IOcrService>());
        Assert.NotNull(sp.GetRequiredService<IExcelService>());
        Assert.NotNull(sp.GetRequiredService<ICadRunner>());
        Assert.NotNull(sp.GetRequiredService<IClaudeClient>());
        Assert.NotNull(sp.GetRequiredService<PromptRegistry>());
        Assert.NotNull(sp.GetRequiredService<NarrativeReader>());
        Assert.NotNull(sp.GetRequiredService<ICutSheetBuilder>());
        Assert.NotNull(sp.GetRequiredService<AdminServices>());
        Assert.NotNull(sp.GetRequiredService<MainViewModel>());
    }

    [Fact]
    public void Real_tool_replaces_placeholder_by_id_and_order_is_kept()
    {
        var errors = new List<string>();
        var tools = ToolCatalog.Merge([new FakeDoorScheduleTool(), new FakeDoorScheduleTool()], ToolCatalog.Placeholders(), errors);
        Assert.Equal(5, tools.Count);
        var door = Assert.Single(tools, t => t.Info.Id == ToolIds.DoorSchedule);
        Assert.IsType<FakeDoorScheduleTool>(door);
        Assert.False(ToolCatalog.IsPlaceholder(door));
        Assert.All(tools.Where(t => t.Info.Id != ToolIds.DoorSchedule), t => Assert.True(ToolCatalog.IsPlaceholder(t)));
        var ids = tools.Select(t => t.Info.Id).ToList();
        Assert.Equal(ToolIds.Order.Where(ids.Contains), ids); // catalog order, whatever tools sit between the placeholders
        Assert.Single(errors); // the duplicate
    }

    [Fact]
    public void Discovery_finds_concrete_tools_and_builds_them_with_ActivatorUtilities()
    {
        var types = ToolCatalog.Discover<ITool>(typeof(P1WiringTests).Assembly);
        Assert.Contains(typeof(FakeDoorScheduleTool), types);
        Assert.Contains(typeof(FakeNeedsServicesTool), types);
        Assert.DoesNotContain(typeof(FakeAbstractTool), types);

        using var d = new TempDir("disc");
        using var sp = AppServices.Build(new JsonSettingsStore(d.Path), s =>
        {
            s.AddSingleton(typeof(FakeDoorScheduleTool), p => ActivatorUtilities.CreateInstance(p, typeof(FakeDoorScheduleTool)));
            s.AddSingleton(typeof(FakeNeedsServicesTool), p => ActivatorUtilities.CreateInstance(p, typeof(FakeNeedsServicesTool)));
            s.AddSingleton(p => new ToolCatalog(p, [typeof(FakeDoorScheduleTool), typeof(FakeNeedsServicesTool)], ToolCatalog.Placeholders()));
        });
        var catalog = sp.GetRequiredService<ToolCatalog>();
        Assert.Empty(catalog.Errors);
        Assert.IsType<FakeDoorScheduleTool>(Assert.Single(catalog.Tools, t => t.Info.Id == ToolIds.DoorSchedule));
        var extra = Assert.IsType<FakeNeedsServicesTool>(Assert.Single(catalog.Tools, t => t.Info.Id == "fake-extra"));
        Assert.Same(sp.GetRequiredService<IClaudeClient>(), extra.Claude);
        Assert.Equal(6, catalog.Tools.Count);

        // The ribbon follows the catalog.
        var eng = sp.GetRequiredService<MainViewModel>().Departments.Single(x => x.Department == Department.Engineering);
        Assert.Contains(eng.Groups.SelectMany(g => g.Tools), b => b.Title == "Door Schedule (real)");
    }

    [Fact]
    public void A_tool_that_fails_to_construct_is_reported_not_fatal()
    {
        var s = new ServiceCollection(); // nothing registered: FakeNeedsServicesTool can't be built
        ToolCatalog.Register(s, [typeof(FakeNeedsServicesTool)], []);
        using var sp = s.BuildServiceProvider();
        var catalog = sp.GetRequiredService<ToolCatalog>();
        Assert.Single(catalog.Errors);
        Assert.Equal(5, catalog.Tools.Count);
        Assert.IsType<MissingCutSheetBuilder>(sp.GetRequiredService<ICutSheetBuilder>());
    }

    [Fact]
    public void Admin_tab_has_admin_sections_and_opens_admin_page()
    {
        using var d = new TempDir("adm");
        var store = new JsonSettingsStore(d.Path);
        store.Save(new AppSettings { IsAdmin = true });
        using var sp = AppServices.Build(store);
        var vm = sp.GetRequiredService<MainViewModel>();
        var admin = vm.Departments.Single(x => x.Department == Department.Admin);
        Assert.False(admin.IsPlaceholder);
        Assert.Equal(AdminSections.All.Select(a => a.Name), admin.Groups[0].Tools.Select(b => b.Title));

        vm.OpenAdmin(AdminSections.Logs);
        var page = Assert.IsType<AdminViewModel>(vm.CurrentPage);
        Assert.Equal(3, page.SelectedIndex);
        vm.OpenAdmin(AdminSections.HouseRules);
        Assert.Same(page, vm.CurrentPage);
        Assert.Equal(2, page.SelectedIndex);
    }

    // ---- usage aggregator ----

    private const string AliceLog = """
        {"ts":"2026-11-03T09:00:00.000-07:00","run":"r1","tool":"door-schedule","event":"start","user":"alice","project":"WACC"}
        {"ts":"2026-11-03T09:01:00.000-07:00","run":"r1","tool":"door-schedule","event":"usage","model":"m","inputTokens":1000,"outputTokens":100,"costUsd":0.50}
        {"ts":"2026-11-03T09:02:00.000-07:00","run":"r1","tool":"door-schedule","event":"complete","durationSec":120,"error":null,"outputs":1,"archived":0,"warnings":0,"inputTokens":1000,"outputTokens":100,"costUsd":0.50}
        not json
        {"ts":"2026-12-01T10:00:00.000-07:00","run":"r2","tool":"finish-hardware-package","event":"start","user":"alice","project":"WACC"}
        {"ts":"2026-12-01T10:00:30.000-07:00","run":"r2","tool":"finish-hardware-package","event":"fail","durationSec":30,"error":"Cancelled","inputTokens":10,"outputTokens":5,"costUsd":1.25}
        {"ts":"2026-12-02T10:00:00.000-07:00","run":"r3","tool":"finish-hardware-package","event":"start","user":"alice","project":"WACC"}
        {"ts":"2026-12-02T10:00:10.000-07:00","run":"r3","tool":"finish-hardware-package","event":"usage","model":"m","inputTokens":20,"outputTokens":2,"costUsd":0.25}
        """;

    private const string AdminLogText = """
        {"ts":"2026-11-03T09:02:00.000-07:00","user":"alice","action":"run.complete","project":"WACC","detail":"door-schedule r1 120s $0.50"}
        {"ts":"2026-12-05T08:00:00.000-07:00","user":"bob","action":"run.complete","project":"Golden Hotel","detail":"door-schedule r9 60s $2.00"}
        {"ts":"2026-12-05T08:00:00.000-07:00","user":"bob","action":"project.open","project":"Golden Hotel"}
        """;

    [Fact]
    public void Usage_aggregator_totals_runs_from_run_and_admin_logs()
    {
        using var d = new TempDir("usage");
        var proj = Project(d, "WACC");
        d.File(@"WACC\Drafting\1 Shop CAD Files\_Assets\_Toolbox\runs\alice.jsonl", AliceLog);
        var company = d.Combine("Company");
        d.File(@"Company\Toolbox Admin\logs\bob.jsonl", AdminLogText);

        var runs = RunLogReader.Collect([proj, d.Combine("missing")], company);
        Assert.Equal(4, runs.Count); // r1 deduped between the two logs
        Assert.Equal("run log", runs.Single(r => r.RunId == "r1").Source);
        Assert.Equal(RunLogReader.StatusIncomplete, runs.Single(r => r.RunId == "r3").Status);
        Assert.Equal(0.25m, runs.Single(r => r.RunId == "r3").CostUsd); // from usage events
        Assert.Equal(RunLogReader.StatusFailed, runs.Single(r => r.RunId == "r2").Status);

        var byUser = UsageAggregator.Summarize(runs, "User");
        Assert.Equal(2.00m, byUser.Single(u => u.Key == "alice").CostUsd);
        Assert.Equal(3, byUser.Single(u => u.Key == "alice").Runs);
        Assert.Equal(2, byUser.Single(u => u.Key == "alice").Failed);
        Assert.Equal(2.00m, byUser.Single(u => u.Key == "bob").CostUsd);

        var byTool = UsageAggregator.Summarize(runs, "Tool");
        Assert.Equal(2.50m, byTool.Single(t => t.Key == "door-schedule").CostUsd);
        Assert.Equal(1.50m, byTool.Single(t => t.Key == "finish-hardware-package").CostUsd);

        Assert.Equal(["WACC", "Golden Hotel"], UsageAggregator.Summarize(runs, "Project").Select(p => p.Key).Order().Reverse());
        Assert.Equal([UsageAggregator.AllMonths, "2026-12", "2026-11"], UsageAggregator.Months(runs));
        var dec = UsageAggregator.InMonth(runs, "2026-12").ToList();
        Assert.Equal(3.50m, dec.Sum(r => r.CostUsd));
        Assert.Equal(["2026-12", "2026-11"], UsageAggregator.Summarize(runs, "Month").Select(m => m.Key));
    }

    [Fact]
    public void Runs_view_model_filters_log_events()
    {
        using var d = new TempDir("runsvm");
        var proj = Project(d, "WACC");
        d.File(@"WACC\Drafting\1 Shop CAD Files\_Assets\_Toolbox\runs\alice.jsonl", AliceLog);
        var runs = RunLogReader.Collect([proj], null);

        using var sp = AppServices.Build(new JsonSettingsStore(d.Combine("settings")));
        var vm = new RunsViewModel(sp.GetRequiredService<AdminServices>());
        vm.Load(runs);
        Assert.Equal(3, vm.Events.Count);
        vm.ToolFilter = "finish-hardware-package";
        Assert.Equal(2, vm.Events.Count);
        vm.StatusFilter = RunLogReader.StatusFailed;
        Assert.Single(vm.Events);
        vm.ClearFiltersCommand.Execute(null);
        vm.FromDate = new DateTime(2026, 12, 2);
        Assert.Single(vm.Events);
        vm.SelectedMonth = "2026-11";
        Assert.Contains("$0.50", vm.Total);
    }

    // ---- house rules editor ----

    [Fact]
    public async Task House_rules_editor_saves_company_and_project_through_safe_writer()
    {
        using var d = new TempDir("rules");
        var company = d.Combine("Company");
        Directory.CreateDirectory(company);
        var store = new JsonSettingsStore(d.Combine("settings"));
        var root = Project(d, "WACC");
        store.Save(new AppSettings { CompanySharedFolder = company, RecentProjects = [root] });
        var svc = new HouseRulesService(store);
        var writer = new SafeFileWriter(() => new DateTime(2026, 12, 17, 9, 30, 0));
        var log = new NullAdminLog();
        var project = new ProjectContext(root);

        var vm = new HouseRulesEditorViewModel(svc, writer, store, log, project);
        Assert.All(vm.Rows, r => Assert.False(r.Overridden));

        // Company: StainTmas off, row height 22.
        vm.Rows.Single(r => r.Name == nameof(HouseRules.StainTmas)).CompanyBool = false;
        vm.Rows.Single(r => r.Name == nameof(HouseRules.RowHeight)).CompanyText = "22";
        await vm.SaveCompanyAsync();
        var file = HouseRulesService.CompanyFile(company)!;
        Assert.True(File.Exists(file), vm.Status);
        Assert.False(svc.Company().StainTmas);
        Assert.Equal(22, svc.Company().RowHeight);

        // Saving again archives the old company file.
        vm.Rows.Single(r => r.Name == nameof(HouseRules.RowHeight)).CompanyText = "24";
        await vm.SaveCompanyAsync();
        Assert.Single(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(file)!, "Archive")));
        Assert.Equal(24, svc.Company().RowHeight);

        // Bad number: not saved.
        vm.Rows.Single(r => r.Name == nameof(HouseRules.RowHeight)).CompanyText = "abc";
        await vm.SaveCompanyAsync();
        Assert.StartsWith("Not saved", vm.Status);
        vm.Load();

        // Project override: only UnknownValue.
        var unknown = vm.Rows.Single(r => r.Name == nameof(HouseRules.UnknownValue));
        unknown.Overridden = true;
        unknown.ProjectText = "VERIFY";
        await vm.SaveProjectAsync();
        var rulesJson = JsonNode.Parse(File.ReadAllText(HouseRulesService.ProjectFile(project)))!.AsObject();
        Assert.Equal(["UnknownValue"], rulesJson.Select(p => p.Key));
        var merged = svc.ForProject(project);
        Assert.Equal("VERIFY", merged.UnknownValue);
        Assert.False(merged.StainTmas); // still the company value
        Assert.True(vm.Rows.Single(r => r.Name == nameof(HouseRules.UnknownValue)).Overridden);
        Assert.Contains(vm.ProjectOverrides, p => p.Project == "WACC" && p.Overrides == "UnknownValue");
        Assert.Contains("houserules.project.save", log.Actions);

        // Removing the override writes an empty object (the old rules.json is archived).
        vm.Rows.Single(r => r.Name == nameof(HouseRules.UnknownValue)).Overridden = false;
        await vm.SaveProjectAsync();
        Assert.Equal("PLEASE SPECIFY", svc.ForProject(project).UnknownValue);
        Assert.Single(Directory.GetFiles(Path.Combine(project.PathOf(FolderStandard.ToolboxData), "Archive")));
    }

    [Fact]
    public async Task House_rules_editor_without_company_folder_does_not_save_company()
    {
        using var d = new TempDir("rules2");
        var store = new JsonSettingsStore(d.Combine("settings"));
        var vm = new HouseRulesEditorViewModel(new HouseRulesService(store), new SafeFileWriter(), store, new NullAdminLog(), null);
        Assert.False(vm.CanSaveCompany);
        Assert.False(vm.HasProject);
        await vm.SaveCompanyAsync();
        Assert.StartsWith("Not saved", vm.Status);
        await vm.SaveProjectAsync();
        Assert.StartsWith("Not saved", vm.Status);
    }

    // ---- settings: connection test, monthly cap, support bundle ----

    [Fact]
    public async Task Connection_test_uses_cheap_tier_one_token_and_never_shows_the_key()
    {
        const string key = "sk-ant-test-0123456789abcdef";
        var ok = new FakeClaude(_ => throw new ClaudeInvalidOutputException("p", ["cut off"], new ClaudeUsage("claude-haiku-5-5", 5, 1, 0m)));
        var log = new NullAdminLog();
        var r = await new ConnectionTester(ok, new FakeKeys(key), log).TestAsync();
        Assert.True(r.Ok);
        Assert.Equal(ClaudeModelCatalog.TierCheap, ok.Last!.Tier);
        Assert.Equal(1, ok.Last.MaxTokens);
        Assert.Contains("key.test", log.Actions);

        var bad = new FakeClaude(_ => throw new InvalidOperationException($"401 invalid x-api-key {key}"));
        r = await new ConnectionTester(bad, new FakeKeys(key), log).TestAsync();
        Assert.False(r.Ok);
        Assert.DoesNotContain(key, r.Message);
        Assert.Contains("401", r.Message);

        var none = new FakeClaude(_ => throw new ClaudeNotConfiguredException("No Anthropic API key is set."));
        r = await new ConnectionTester(none, new FakeKeys(null), log).TestAsync();
        Assert.False(r.Ok);
    }

    [Fact]
    public async Task Monthly_cap_defaults_to_20_and_admin_saves_to_company_file()
    {
        using var d = new TempDir("cap");
        var store = new JsonSettingsStore(d.Combine("settings"));
        var cap = new CompanySettingsService(store, new SafeFileWriter());
        Assert.Equal(20m, cap.MonthlyCapUsd());

        await cap.SaveMonthlyCapAsync(35m); // no company folder: local
        Assert.Equal(35m, cap.MonthlyCapUsd());

        var company = d.Combine("Company");
        Directory.CreateDirectory(company);
        store.Save(new AppSettings { CompanySharedFolder = company });
        var where = await cap.SaveMonthlyCapAsync(25m);
        Assert.Equal(CompanySettingsService.CompanyFile(company), where);
        Assert.Equal(25m, cap.MonthlyCapUsd());
    }

    [Fact]
    public async Task Support_bundle_has_settings_without_secrets_diagnostics_and_logs()
    {
        using var d = new TempDir("bundle");
        var settings = d.File("settings.json", """{"Theme":"Dark","ApiKey":"sk-ant-abc123","KeySource":"company","note":"sk-ant-zzz999"}""");
        d.File(@"logs\crash.log", "boom sk-ant-qqq111");
        var target = d.Combine("out", "bundle.zip");
        var res = await SupportBundle.CreateAsync(target, settings, d.Combine("logs"),
            [new DiagnosticResult("AutoCAD", false, "not found")], new Workspace(d.Combine("work")), new SafeFileWriter());
        Assert.Equal(Path.GetFullPath(target), res.TargetPath);

        using var zip = System.IO.Compression.ZipFile.OpenRead(target);
        Assert.Equal(["diagnostics.txt", "logs/crash.log", "settings.json"], zip.Entries.Select(e => e.FullName).Order());
        string Read(string n) { using var r = new StreamReader(zip.GetEntry(n)!.Open()); return r.ReadToEnd(); }
        var s = Read("settings.json");
        Assert.DoesNotContain("sk-ant", s);
        Assert.DoesNotContain("ApiKey", s);
        Assert.Contains("KeySource", s);
        Assert.Contains("[FAIL] AutoCAD", Read("diagnostics.txt"));
        Assert.DoesNotContain("sk-ant", Read("logs/crash.log"));
    }

    // ---- review grid undo ----

    [Fact]
    public async Task Review_undo_restores_last_cell_edits()
    {
        var vm = new ReviewViewModel("g",
        [
            new ReviewTable
            {
                Title = "T", Columns = ["TAG", "DESC"],
                Rows = [new() { ["TAG"] = "PL-1", ["DESC"] = "A" }, new() { ["TAG"] = "PL-2", ["DESC"] = "B" }],
            },
        ]);
        var t = vm.Tables[0].Table;
        Assert.False(vm.UndoCommand.CanExecute(null));
        t.Rows[0][1] = "A2";
        t.Rows[1][1] = "B2";
        vm.AddRowCommand.Execute(null); // a new row isn't an "edit"
        Assert.Equal(2, vm.UndoCount);
        vm.UndoCommand.Execute(null);
        Assert.Equal("B", t.Rows[1][1]);
        vm.UndoCommand.Execute(null);
        Assert.Equal("A", t.Rows[0][1]);
        Assert.False(vm.UndoCommand.CanExecute(null));

        // Sorting the view doesn't change the approved order.
        vm.Tables[0].View.Sort = "c0 DESC";
        vm.ApproveCommand.Execute(null);
        var r = await vm.Result;
        Assert.Equal("PL-1", r.Tables[0].Rows[0]["TAG"]);
    }
}
