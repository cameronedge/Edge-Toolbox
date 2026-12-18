using Microsoft.Extensions.DependencyInjection;
using Toolbox.App;
using Toolbox.App.Services;
using Toolbox.App.Services.Updates;
using Toolbox.App.ViewModels;
using Toolbox.App.ViewModels.Admin;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Tools;
using Velopack.Sources;

namespace Toolbox.Tests.Shell;

internal sealed class P2Temp : IDisposable
{
    public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"tbx-p2-{Guid.NewGuid():N}")).FullName;
    public string Sub(string name) => Directory.CreateDirectory(System.IO.Path.Combine(Path, name)).FullName;
    public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
}

internal sealed class RecordingKeys : IKeyStore
{
    public string? Key { get; private set; }
    public string? GetApiKey() => Key;
    public void SetApiKey(string key) => Key = key;
    public void ClearApiKey() => Key = null;
    public string KeySource { get; set; } = "company";
}

internal sealed class FakeDiagnostics(params DiagnosticResult[] results) : IDiagnostics
{
    public int Runs { get; private set; }
    public Task<IReadOnlyList<DiagnosticResult>> RunAsync(IProjectContext? project, CancellationToken ct = default)
    {
        Runs++;
        return Task.FromResult<IReadOnlyList<DiagnosticResult>>(results);
    }
    public bool IsFullAutoCadAvailable(out string? accoreconsolePath) { accoreconsolePath = null; return false; }
    public bool IsOnlineOnly(string path) => false;
    public bool IsLocked(string path) => false;
}

internal sealed class FakeDialogs : IDialogService
{
    public string? Folder { get; set; }
    public Task<string> AskAsync(Question question, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> ConfirmAsync(string message, CancellationToken ct) => Task.FromResult(true);
    public string? BrowseFile(InputSpec spec, string? initialFolder) => null;
    public string? BrowseFolder(string title, string? initialFolder) => Folder;
    public bool ShowSettings() => false;
    public void ShowMessage(string title, string message) { }
    public string? SaveFile(string title, string filter, string defaultName) => null;
}

internal sealed class FakeUpdates : IUpdateService
{
    public UpdateCheckResult? Last { get; private set; }
    public event EventHandler<UpdateCheckResult>? Checked;
    public UpdateCheckResult Next { get; set; } = new(UpdateState.NotConfigured, "not configured");
    public string? ReadyVersion => Last?.IsAvailable == true ? Last.Version : null;
    public int Restarts { get; private set; }
    public int ExitApplies { get; private set; }
    public int Checks { get; private set; }
    public Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        Checks++;
        Last = Next;
        Checked?.Invoke(this, Next);
        return Task.FromResult(Next);
    }
    public void RestartToApply() => Restarts++;
    public void ApplyOnExit() => ExitApplies++;
}

public class P2UpdateTests
{
    [Theory]
    [InlineData("dev", "dev")]
    [InlineData("beta", "beta")]
    [InlineData("stable", "stable")]
    [InlineData("STABLE ", "stable")]
    [InlineData("main", "stable")]
    [InlineData("", "stable")]
    [InlineData(null, "stable")]
    [InlineData("nightly", "stable")]
    public void Channel_maps_to_velopack_channel(string? app, string expected) =>
        Assert.Equal(expected, UpdateChannels.ToVelopack(app));

    [Fact]
    public void Branches_map_to_channels()
    {
        Assert.Equal("dev", UpdateChannels.BranchFor("dev"));
        Assert.Equal("beta", UpdateChannels.BranchFor("beta"));
        Assert.Equal("main", UpdateChannels.BranchFor("stable"));
        Assert.True(UpdateChannels.IsPrerelease("dev"));
        Assert.True(UpdateChannels.IsPrerelease("beta"));
        Assert.False(UpdateChannels.IsPrerelease("stable"));
    }

    [Fact]
    public void Default_source_is_the_company_release_folder_with_a_channel_subfolder()
    {
        var plan = UpdateSourceSelector.Plan(UpdateSourceConfig.Default, "beta", hasToken: false);
        Assert.True(plan.Configured);
        Assert.Equal(UpdateSourceConfig.Folder, plan.Kind);
        Assert.Equal(UpdateSourceConfig.DefaultFolder, plan.Location);
        Assert.Equal("beta", plan.Channel);
        Assert.False(plan.NeedsToken);
        Assert.Equal(UpdateSourceConfig.DefaultFolder + @"\beta", UpdateSourceSelector.FeedFolder(plan.Location!, plan.Channel));
        // A blank folder in company settings also means the default.
        Assert.Equal(UpdateSourceConfig.DefaultFolder, UpdateSourceSelector.Plan(new(UpdateSourceConfig.Folder, " "), "stable", false).Location);
    }

    [Fact]
    public void Folder_source_selects_a_simple_file_source()
    {
        var plan = UpdateSourceSelector.Plan(new UpdateSourceConfig("Folder", @"\\server\share\Toolbox Releases"), "dev", false);
        Assert.True(plan.Configured);
        Assert.False(plan.NeedsToken);
        Assert.Equal("dev", plan.Channel);
        var src = Assert.IsType<SimpleFileSource>(UpdateSourceSelector.Create(plan, () => null));
        Assert.Equal(@"\\server\share\Toolbox Releases\dev", src.BaseDirectory.FullName);
    }

    [Fact]
    public void GitHub_source_needs_a_token_and_uses_prerelease_for_dev_and_beta()
    {
        var noToken = UpdateSourceSelector.Plan(new UpdateSourceConfig(UpdateSourceConfig.GitHub, null), "beta", false);
        Assert.False(noToken.Configured);
        Assert.True(noToken.NeedsToken);
        Assert.Equal(UpdateSourceConfig.DefaultGitHubRepo, noToken.Location);

        var beta = UpdateSourceSelector.Plan(new UpdateSourceConfig(UpdateSourceConfig.GitHub, null), "beta", true);
        Assert.True(beta.Configured);
        Assert.True(beta.Prerelease);
        Assert.IsType<GithubSource>(UpdateSourceSelector.Create(beta, () => "test-token")); // constructing makes no request

        var stable = UpdateSourceSelector.Plan(new UpdateSourceConfig(UpdateSourceConfig.GitHub, "https://github.com/acme/repo"), "stable", true);
        Assert.False(stable.Prerelease);

        var bad = UpdateSourceSelector.Plan(new UpdateSourceConfig(UpdateSourceConfig.GitHub, "https://example.com/x"), "stable", true);
        Assert.False(bad.Configured);
        Assert.False(UpdateSourceSelector.Plan(new UpdateSourceConfig("ftp", "x"), "stable", true).Configured);
    }

    [Fact]
    public async Task Update_source_is_kept_locally_until_the_company_folder_is_set_then_in_company_settings()
    {
        using var t = new P2Temp();
        var store = new JsonSettingsStore(t.Sub("settings"));
        var company = new CompanySettingsService(store, new SafeFileWriter());
        Assert.Equal(UpdateSourceConfig.Default, company.UpdateSource());

        await company.SaveUpdateSourceAsync(new UpdateSourceConfig(UpdateSourceConfig.Folder, @"C:\feed"));
        Assert.Equal(@"C:\feed", company.UpdateSource().Location);

        var shared = t.Sub("shared");
        store.Save(new AppSettings { CompanySharedFolder = shared });
        var where = await company.SaveUpdateSourceAsync(new UpdateSourceConfig(UpdateSourceConfig.GitHub, UpdateSourceConfig.DefaultGitHubRepo));
        Assert.Equal(CompanySettingsService.CompanyFile(shared), where);
        Assert.Equal(UpdateSourceConfig.GitHub, company.UpdateSource().Kind);
        Assert.DoesNotContain("token", File.ReadAllText(where), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Update_banner_shows_and_apply_is_blocked_while_a_tool_runs()
    {
        using var t = new P2Temp();
        var updates = new FakeUpdates { Next = new(UpdateState.Ready, UpdateSchedule.ReadyText("1.2.3"), "1.2.3") };
        using var sp = AppServices.Build(new JsonSettingsStore(t.Sub("settings")), s => { s.AddSingleton<IUpdateService>(updates); s.AddSingleton<IDialogService>(new FakeDialogs()); });
        var vm = sp.GetRequiredService<MainViewModel>();
        Assert.False(vm.UpdateAvailable);
        await vm.CheckForUpdatesAsync();
        Assert.True(vm.UpdateAvailable);
        Assert.Equal("Update 1.2.3 ready – restart to apply", vm.UpdateText);
        Assert.True(vm.ApplyUpdateCommand.CanExecute(null));

        var isBusy = typeof(MainViewModel).GetProperty(nameof(MainViewModel.IsBusy))!;
        isBusy.SetValue(vm, true); // a tool run in progress: no restart, no apply on exit
        Assert.False(vm.ApplyUpdateCommand.CanExecute(null));
        vm.OnExiting();
        Assert.Equal(0, updates.ExitApplies);
        isBusy.SetValue(vm, false);

        vm.ApplyUpdateCommand.Execute(null);
        Assert.Equal(1, updates.Restarts);
        vm.OnExiting(); // ignored the restart: applied on a normal exit
        Assert.Equal(1, updates.ExitApplies);
    }
}

public class P2AccessTests
{
    [Theory]
    // user, local flag, folder set, company list (null = none), debug build, expected
    [InlineData("jsmith", true, false, null, false, true)]     // no company folder: local flag
    [InlineData("jsmith", false, false, null, false, false)]
    [InlineData("jsmith", false, true, "jsmith,boss", false, true)]  // listed
    [InlineData("EDGE\\JSmith", false, true, "jsmith", false, true)] // domain + case
    [InlineData("jsmith", true, true, "boss", false, false)]   // release: local flag ignored with company folder
    [InlineData("jsmith", true, true, "boss", true, true)]     // debug: local flag still counts
    [InlineData("jsmith", true, true, null, false, false)]     // folder set but no list / unreadable: fail closed
    [InlineData("jsmith", false, true, null, true, false)]
    public void Admin_resolution(string user, bool local, bool folder, string? list, bool debug, bool expected) =>
        Assert.Equal(expected, AdminResolver.IsAdmin(user, local, folder, list?.Split(','), debug));

    [Fact]
    public void Normalizes_user_names()
    {
        Assert.Equal("jsmith", AdminResolver.NormalizeUser(@"EDGE\JSmith"));
        Assert.Equal("jsmith", AdminResolver.NormalizeUser("jsmith@edge.com"));
        Assert.Equal("", AdminResolver.NormalizeUser(null));
    }

    [Fact]
    public async Task Admins_come_from_company_settings_when_the_folder_is_set()
    {
        using var t = new P2Temp();
        var store = new JsonSettingsStore(t.Sub("settings"));
        var company = new CompanySettingsService(store, new SafeFileWriter());
        var access = new AdminAccess(store, company) { UserName = "jsmith" };

        store.Save(new AppSettings { IsAdmin = true });
        Assert.True(access.IsCurrentUserAdmin()); // no company folder: local flag

        var s = store.Load();
        s.CompanySharedFolder = t.Sub("shared");
        store.Save(s);
        Assert.Null(company.Admins());
        Assert.True(await company.SeedAdminIfMissingAsync("jsmith"));
        Assert.False(await company.SeedAdminIfMissingAsync("someone")); // list exists: no change
        Assert.Equal(["jsmith"], company.Admins()!);
        Assert.True(access.IsCurrentUserAdmin());

        await company.SaveAdminsAsync(["boss"]);
        Assert.Equal(AdminResolver.IsDebugBuild, access.IsCurrentUserAdmin()); // local flag only counts in DEBUG
        await Assert.ThrowsAsync<ArgumentException>(() => company.SaveAdminsAsync([" "]));
    }

    [Fact]
    public void Feature_flags_hide_tools_per_user_with_a_default_and_admins_see_all()
    {
        var v = new ToolVisibility
        {
            DefaultHidden = ["wo-package-builder"],
            Users = new() { ["jsmith"] = ["door-schedule"], ["boss"] = [] },
        };
        Assert.Equal(["wo-package-builder"], v.HiddenFor("someone"));
        Assert.Equal(["door-schedule"], v.HiddenFor(@"EDGE\JSmith"));
        Assert.Empty(v.HiddenFor("boss"));

        string[] tools = ["door-schedule", "wo-package-builder", "shop-drawing-review"];
        Assert.Equal(["door-schedule", "shop-drawing-review"], ToolVisibility.Filter(tools, x => x, v.HiddenFor("someone"), isAdmin: false));
        Assert.Equal(["wo-package-builder", "shop-drawing-review"], ToolVisibility.Filter(tools, x => x, v.HiddenFor("jsmith"), isAdmin: false));
        Assert.Equal(tools, ToolVisibility.Filter(tools, x => x, v.HiddenFor("jsmith"), isAdmin: true));
    }

    [Fact]
    public async Task Ribbon_hides_tools_hidden_for_the_current_user()
    {
        using var t = new P2Temp();
        var store = new JsonSettingsStore(t.Sub("settings"));
        var shared = t.Sub("shared");
        store.Save(new AppSettings { CompanySharedFolder = shared, IsAdmin = false });
        var company = new CompanySettingsService(store, new SafeFileWriter());
        await company.SaveAdminsAsync(["someone-else"]);
        await company.SaveToolVisibilityAsync(new ToolVisibility { Users = new() { [Environment.UserName] = [ToolIds.DoorSchedule] } });

        using var sp = AppServices.Build(store, s => { s.AddSingleton<IUpdateService>(new FakeUpdates()); s.AddSingleton<IDialogService>(new FakeDialogs()); });
        var vm = sp.GetRequiredService<MainViewModel>();
        Assert.False(vm.IsAdmin);
        Assert.DoesNotContain(vm.Departments, d => d.Department == Department.Admin);
        var ids = vm.Departments.SelectMany(d => d.Groups).SelectMany(g => g.Tools).OfType<ToolButtonViewModel>().Select(b => b.Tool.Info.Id).ToList();
        Assert.DoesNotContain(ToolIds.DoorSchedule, ids);
        Assert.Contains(ToolIds.ShopDrawingReview, ids);

        await company.SaveAdminsAsync([Environment.UserName]); // admins see everything
        vm.RefreshAccess();
        Assert.True(vm.IsAdmin);
        ids = vm.Departments.SelectMany(d => d.Groups).SelectMany(g => g.Tools).OfType<ToolButtonViewModel>().Select(b => b.Tool.Info.Id).ToList();
        Assert.Contains(ToolIds.DoorSchedule, ids);
    }

    [Fact]
    public async Task Flags_page_edits_and_saves_visibility_for_a_user()
    {
        using var t = new P2Temp();
        var store = new JsonSettingsStore(t.Sub("settings"));
        store.Save(new AppSettings { CompanySharedFolder = t.Sub("shared"), IsAdmin = true });
        using var sp = AppServices.Build(store, s => { s.AddSingleton<IUpdateService>(new FakeUpdates()); s.AddSingleton<IDialogService>(new FakeDialogs()); });
        var flags = new FlagsSectionViewModel(sp.GetRequiredService<AdminServices>());
        Assert.True(flags.CanEditCompany);
        flags.NewUser = @"EDGE\Pat";
        flags.AddUserCommand.Execute(null);
        Assert.Equal("pat", flags.SelectedUser);
        flags.Tools.Single(r => r.Id == ToolIds.DoorSchedule).Visible = false;
        await flags.SaveFlagsAsync();
        var saved = sp.GetRequiredService<CompanySettingsService>().ToolVisibility();
        Assert.Equal([ToolIds.DoorSchedule], saved.HiddenFor("pat"));
        Assert.Empty(saved.HiddenFor("someone"));
    }
}

public class P2WizardTests
{
    private static (FirstRunViewModel vm, JsonSettingsStore store, RecordingKeys keys, FakeDiagnostics diag, P2Temp dir) Make()
    {
        var dir = new P2Temp();
        var store = new JsonSettingsStore(dir.Sub("settings"));
        var keys = new RecordingKeys();
        var diag = new FakeDiagnostics(new DiagnosticResult("AutoCAD", true, "ok"), new DiagnosticResult("Library", false, "not found"));
        var company = new CompanySettingsService(store, new SafeFileWriter());
        var vm = new FirstRunViewModel(store, keys, diag, new FakeDialogs(), new NullAdminLog(), company,
            new AdminAccess(store, company) { UserName = "jsmith" },
            new ConnectionTester(new FakeClaude(_ => keys.GetApiKey() is null
                ? throw new ClaudeNotConfiguredException("No Anthropic API key is set.")
                : throw new ClaudeInvalidOutputException("p", ["cut off"], new ClaudeUsage("claude-haiku-5-5", 5, 1, 0m))), keys, new NullAdminLog()));
        return (vm, store, keys, diag, dir);
    }

    [Fact]
    public void Shows_on_first_launch_and_not_after_skip()
    {
        var (vm, store, _, _, dir) = Make();
        using var _d = dir;
        Assert.True(FirstRunViewModel.ShouldShow(store));
        var closed = false;
        vm.RequestClose += (_, _) => closed = true;
        vm.SkipCommand.Execute(null);
        Assert.True(closed);
        Assert.Equal("skipped", vm.Outcome);
        Assert.False(FirstRunViewModel.ShouldShow(store));
        Assert.Null(store.Load().CompanySharedFolder); // nothing changed by skipping

        var s = store.Load();
        s.CutSheetLibrary = "";
        store.Save(s);
        Assert.True(FirstRunViewModel.ShouldShow(store)); // key setting missing: show again
    }

    [Fact]
    public async Task Walks_the_steps_saves_settings_key_and_runs_diagnostics()
    {
        var (vm, store, keys, diag, dir) = Make();
        using var _d = dir;
        Assert.Equal(FirstRunViewModel.SharedStep, vm.Step);
        Assert.False(vm.BackCommand.CanExecute(null));
        Assert.True(vm.SetSharedLater);
        Assert.Equal(new AppSettings().CutSheetLibrary, vm.LibraryPath); // defaults to the company library path

        vm.SetSharedLater = false;
        await vm.NextCommand.ExecuteAsync(null);
        Assert.Equal(FirstRunViewModel.SharedStep, vm.Step); // empty folder and not "later": stays
        Assert.NotEmpty(vm.Error);

        var shared = dir.Sub("shared");
        vm.SharedFolder = shared;
        await vm.NextCommand.ExecuteAsync(null);
        Assert.Equal(FirstRunViewModel.LibraryStep, vm.Step);

        vm.LibraryPath = "";
        await vm.NextCommand.ExecuteAsync(null);
        Assert.Equal(FirstRunViewModel.LibraryStep, vm.Step);
        var lib = dir.Sub("lib");
        vm.LibraryPath = lib;
        await vm.NextCommand.ExecuteAsync(null);
        Assert.Equal(FirstRunViewModel.KeyStep, vm.Step);

        vm.BackCommand.Execute(null);
        Assert.Equal(FirstRunViewModel.LibraryStep, vm.Step);
        await vm.NextCommand.ExecuteAsync(null);

        vm.PersonalKey = true;
        vm.EnterKey("sk-test-not-a-real-key");
        Assert.Equal("sk-test-not-a-real-key", keys.Key);
        Assert.Equal("personal", keys.KeySource);
        Assert.DoesNotContain("sk-test", vm.KeyStatus);

        await vm.NextCommand.ExecuteAsync(null);
        Assert.Equal(FirstRunViewModel.DiagnosticsStep, vm.Step);
        Assert.Equal(1, diag.Runs);
        Assert.Equal(2, vm.Results.Count);
        Assert.Contains("1 of 2", vm.DiagnosticsSummary);
        var s = store.Load();
        Assert.Equal(shared, s.CompanySharedFolder);
        Assert.Equal(lib, s.CutSheetLibrary);
        Assert.Equal("personal", s.KeySource);
        Assert.DoesNotContain("sk-test", File.ReadAllText(store.FilePath));
        Assert.True(vm.IsLastStep);
        Assert.Equal("Finish", vm.NextLabel);

        await vm.NextCommand.ExecuteAsync(null);
        Assert.Equal("finished", vm.Outcome);
        Assert.False(FirstRunViewModel.ShouldShow(store));
    }

    [Fact]
    public void Closing_the_window_counts_as_skip()
    {
        var (vm, store, _, _, dir) = Make();
        using var _d = dir;
        vm.Dismissed();
        Assert.Equal("skipped", vm.Outcome);
        Assert.False(FirstRunViewModel.ShouldShow(store));
    }

    [Fact]
    public async Task Personal_key_only_setup_works_without_any_company_setup()
    {
        var (vm, store, keys, _, dir) = Make();
        using var _d = dir;
        Assert.True(vm.SetSharedLater);                 // company folder: set later
        await vm.NextCommand.ExecuteAsync(null);       // -> library (default kept)
        await vm.NextCommand.ExecuteAsync(null);       // -> key
        Assert.Equal(FirstRunViewModel.KeyStep, vm.Step);

        await vm.TestConnectionAsync();                 // no key yet
        Assert.False(vm.ConnectionOk);

        vm.PersonalKey = true;
        vm.EnterKey("sk-ant-test-personal");
        await vm.TestConnectionAsync();
        Assert.True(vm.ConnectionOk);
        Assert.DoesNotContain("sk-ant", vm.ConnectionStatus);

        await vm.NextCommand.ExecuteAsync(null);       // -> diagnostics
        await vm.NextCommand.ExecuteAsync(null);       // finish
        var s = store.Load();
        Assert.Null(s.CompanySharedFolder);
        Assert.Equal(new AppSettings().CutSheetLibrary, s.CutSheetLibrary);
        Assert.Equal("personal", s.KeySource);
        Assert.Equal("personal", keys.KeySource);
        Assert.Equal("finished", vm.Outcome);
    }

    [Fact]
    public void A_missing_key_is_recognised_even_when_a_tool_wraps_it()
    {
        var none = new ClaudeNotConfiguredException("No Anthropic API key is set.");
        Assert.True(ToolPageViewModel.IsMissingKey(none));
        Assert.True(ToolPageViewModel.IsMissingKey(new InvalidOperationException("step failed", none)));
        Assert.True(ToolPageViewModel.IsMissingKey(new AggregateException(new IOException("x"), none)));
        Assert.False(ToolPageViewModel.IsMissingKey(new InvalidOperationException("other")));
        Assert.False(ToolPageViewModel.IsMissingKey(null));
    }
}

public class P2LibraryTests
{
    private static void Lib(string root, params (string Key, string Type, string Mfr, string Model, string File)[] rows)
    {
        Directory.CreateDirectory(root);
        var lines = new List<string> { "Key,Type,Manufacturer,Model,Description,Category,File" };
        lines.AddRange(rows.Select(r => $"{r.Key},{r.Type},{r.Mfr},{r.Model},{r.Key} desc,Hardware,{r.File}"));
        File.WriteAllLines(Path.Combine(root, "library.csv"), lines);
    }

    private static void Put(string root, string rel, string content)
    {
        var p = Path.Combine(root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
    }

    [Fact]
    public void Dry_run_lists_additions_skips_conflicts_and_missing_without_writing()
    {
        using var t = new P2Temp();
        var old = t.Sub("old");
        var neu = t.Sub("new");
        Lib(old, ("A", "MFR", "ACME", "1", @"PDFs\A.pdf"), ("B", "MFR", "ACME", "2", @"PDFs\B.pdf"),
            ("C", "MFR", "ACME", "3", @"PDFs\C.pdf"), ("D", "MFR", "ACME", "4", @"PDFs\D.pdf"), ("E", "MFR", "ACME", "5", @"PDFs\missing.pdf"));
        Put(old, @"PDFs\A.pdf", "a"); Put(old, @"PDFs\B.pdf", "b"); Put(old, @"PDFs\C.pdf", "c"); Put(old, @"PDFs\D.pdf", "d");
        Lib(neu, ("B", "MFR", "ACME", "2", @"PDFs\B.pdf"));
        Put(neu, @"PDFs\B.pdf", "b");
        Put(neu, @"PDFs\C.pdf", "different");
        Put(neu, @"PDFs\D.pdf", "d"); // copied by hand: registered only
        var before = Directory.GetFiles(t.Path, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText);

        var plan = LibraryMaintenance.PlanImport(old, neu);
        Assert.Equal(["A", "D"], plan.WouldAdd);
        Assert.Equal(["D"], plan.AlreadyRegistered);
        Assert.Equal(["B"], plan.SkippedExisting);
        Assert.Single(plan.Conflicts, c => c.StartsWith("C:"));
        Assert.Single(plan.MissingFiles, m => m.StartsWith("E:"));
        Assert.True(plan.HasWork);
        Assert.Contains("2 to add", plan.Summary);
        Assert.Contains("Would add (2)", plan.Details());
        var after = Directory.GetFiles(t.Path, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText);
        Assert.Equal(before, after); // dry run wrote nothing
    }

    [Fact]
    public void Dry_run_rejects_a_folder_without_an_index_or_the_same_folder()
    {
        using var t = new P2Temp();
        var lib = t.Sub("lib");
        Assert.Throws<FileNotFoundException>(() => LibraryMaintenance.PlanImport(t.Sub("empty"), lib));
        Lib(lib);
        Assert.Throws<ArgumentException>(() => LibraryMaintenance.PlanImport(lib, lib + "\\"));
    }

    [Fact]
    public async Task Library_page_previews_then_imports_on_confirm_and_lists_ai_gen_sheets()
    {
        using var t = new P2Temp();
        var old = t.Sub("old");
        var neu = t.Sub("new");
        Lib(old, ("A", "MFR", "ACME", "1", @"PDFs\A.pdf"), ("AI-X", "AI", "ACME", "9", @"AI\AI-X.json"));
        Put(old, @"PDFs\A.pdf", "a"); Put(old, @"AI\AI-X.json", "{}");
        var store = new JsonSettingsStore(t.Sub("settings"));
        store.Save(new AppSettings { CutSheetLibrary = neu, IsAdmin = true });
        using var sp = AppServices.Build(store, s => { s.AddSingleton<IUpdateService>(new FakeUpdates()); s.AddSingleton<IDialogService>(new FakeDialogs()); });
        var lib = new LibrarySectionViewModel(sp.GetRequiredService<AdminServices>());

        await lib.PreviewImportAsync(old);
        Assert.NotNull(lib.PendingPlan);
        Assert.False(File.Exists(Path.Combine(neu, "library.csv"))); // nothing yet
        Assert.True(lib.ConfirmImportCommand.CanExecute(null));
        await lib.ConfirmImportAsync();
        Assert.Null(lib.PendingPlan);
        Assert.True(File.Exists(Path.Combine(neu, @"PDFs\A.pdf")));
        Assert.Contains("Imported 2", lib.Status);

        // an MFR entry for the same product clears the AI GEN one
        await lib.FindAiGenSheetsAsync();
        Assert.Equal("AI-X", Assert.Single(lib.AiGen).Key);
        Assert.Equal(["AI-X"], LibraryMaintenance.AiGenNeedingPdf(neu).Select(e => e.Key));
        File.AppendAllText(Path.Combine(neu, "library.csv"), "\r\nX,MFR,ACME,9,x,Hardware,PDFs\\X.pdf\r\n");
        Assert.Empty(LibraryMaintenance.AiGenNeedingPdf(neu));
    }
}

public class P2NoHangTests
{
    /// <summary>Without a running WPF app every modal entry point fails fast instead of blocking a test host.</summary>
    [Fact]
    public void Real_dialog_service_never_blocks_without_an_app()
    {
        using var t = new P2Temp();
        using var sp = AppServices.Build(new JsonSettingsStore(t.Sub("settings")), s => s.AddSingleton<IUpdateService>(new FakeUpdates()));
        var d = sp.GetRequiredService<IDialogService>();
        Assert.IsType<WpfDialogService>(d);
        Assert.Throws<InvalidOperationException>(() => d.ShowMessage("t", "m"));
        Assert.Throws<InvalidOperationException>(() => d.ShowSettings());
        Assert.Throws<InvalidOperationException>(() => d.BrowseFolder("t", null));
        Assert.Throws<InvalidOperationException>(() => d.SaveFile("t", "*.*|*.*", "x"));
        // These throw before returning a Task (nothing is awaited), so check synchronously.
        Assert.True(ThrowsNow(() => d.ConfirmAsync("m", default)));
        Assert.True(ThrowsNow(() => d.AskAsync(new Question("q", "q?", ["a"]), default)));
    }

    private static bool ThrowsNow(Func<Task> start)
    {
        try { start(); return false; }
        catch (InvalidOperationException) { return true; }
    }
}
