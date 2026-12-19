using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Toolbox.App;
using Toolbox.App.Services;
using Toolbox.App.Services.Updates;
using Toolbox.App.ViewModels;
using Toolbox.Core;
using Toolbox.Tools;
using Xunit;

namespace Toolbox.Tests.Shell;

/// <summary>A fake Velopack: a feed with an optional newer version, or no feed at all.</summary>
internal sealed class FakeEngine : IUpdateEngine
{
    public bool IsInstalled { get; set; } = true;
    public string? CurrentVersion { get; set; } = "0.3.0-beta.1";
    public string? PendingVersion { get; set; }
    public string? FeedVersion { get; set; }
    public Exception? FeedError { get; set; }
    public Exception? DownloadError { get; set; }
    public List<UpdatePlan> Plans { get; } = [];
    public int Downloads { get; private set; }
    public int Restarts { get; private set; }
    public int ExitApplies { get; private set; }

    public Task<string?> FindNewerAsync(UpdatePlan plan, Func<string?> token, CancellationToken ct)
    {
        Plans.Add(plan);
        if (FeedError is { } e) throw e;
        return Task.FromResult(FeedVersion);
    }

    public Task DownloadAsync(Action<int>? progress, CancellationToken ct)
    {
        if (DownloadError is { } e) throw e;
        Downloads++;
        PendingVersion = FeedVersion;
        return Task.CompletedTask;
    }

    public void ApplyAndRestart() => Restarts++;
    public void ApplyOnExit() => ExitApplies++;
}

public class UpdateServiceTests
{
    private static (UpdateService svc, FakeEngine engine, JsonSettingsStore store, CompanySettingsService company) Make(P2Temp t, string feed)
    {
        var store = new JsonSettingsStore(t.Sub("settings"));
        var company = new CompanySettingsService(store, new SafeFileWriter());
        company.SaveUpdateSourceAsync(new UpdateSourceConfig(UpdateSourceConfig.Folder, feed)).GetAwaiter().GetResult();
        var engine = new FakeEngine();
        return (new UpdateService(store, company, new UpdateTokenStore(store), engine), engine, store, company);
    }

    [Fact]
    public async Task Newer_version_is_downloaded_in_the_background_then_ready_to_restart()
    {
        using var t = new P2Temp();
        var (svc, engine, _, _) = Make(t, t.Sub("feed"));
        engine.FeedVersion = "0.3.0-beta.2";

        var r = await svc.CheckAsync();
        Assert.Equal(UpdateState.Ready, r.State);
        Assert.Equal("Update 0.3.0-beta.2 ready – restart to apply", r.Message);
        Assert.Equal("0.3.0-beta.2", svc.ReadyVersion);
        Assert.Equal(1, engine.Downloads);
        Assert.Equal("beta", engine.Plans[0].Channel);

        // The next check (4 hours later) finds the same version: no second download.
        Assert.Equal(UpdateState.Ready, (await svc.CheckAsync()).State);
        Assert.Equal(1, engine.Downloads);

        svc.RestartToApply();
        Assert.Equal(1, engine.Restarts);
        svc.ApplyOnExit();
        Assert.Equal(1, engine.ExitApplies);
    }

    [Fact]
    public async Task Up_to_date_does_nothing_and_exit_applies_nothing()
    {
        using var t = new P2Temp();
        var (svc, engine, _, _) = Make(t, t.Sub("feed"));
        var r = await svc.CheckAsync();
        Assert.Equal(UpdateState.UpToDate, r.State);
        Assert.Null(svc.ReadyVersion);
        Assert.Throws<InvalidOperationException>(svc.RestartToApply);
        svc.ApplyOnExit();
        Assert.Equal(0, engine.ExitApplies);
    }

    [Theory]
    [InlineData(typeof(DirectoryNotFoundException))]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(System.Net.Http.HttpRequestException))]
    public async Task Unreachable_feed_is_silent_and_retried_sooner(Type error)
    {
        using var t = new P2Temp();
        var (svc, engine, _, _) = Make(t, @"Q:\not\mapped");
        engine.FeedError = (Exception)Activator.CreateInstance(error, "offline")!;
        var r = await svc.CheckAsync();
        Assert.Equal(UpdateState.Unreachable, r.State);
        Assert.False(r.IsAvailable);
        Assert.Equal(UpdateSchedule.Retry, UpdateSchedule.Next(r));
        Assert.Equal(UpdateSchedule.Normal, UpdateSchedule.Next(new(UpdateState.UpToDate, "")));
    }

    [Fact]
    public async Task A_download_from_an_earlier_session_stays_ready_when_the_feed_is_offline()
    {
        using var t = new P2Temp();
        var (svc, engine, _, _) = Make(t, t.Sub("feed"));
        engine.PendingVersion = "0.3.0-beta.2";
        engine.FeedError = new IOException("Z: not mapped");
        var r = await svc.CheckAsync();
        Assert.Equal(UpdateState.Ready, r.State);
        Assert.Equal("0.3.0-beta.2", r.Version);
    }

    [Fact]
    public async Task Interrupted_download_is_retried_later()
    {
        using var t = new P2Temp();
        var (svc, engine, _, _) = Make(t, t.Sub("feed"));
        engine.FeedVersion = "0.3.1";
        engine.DownloadError = new IOException("network name no longer available");
        Assert.Equal(UpdateState.Unreachable, (await svc.CheckAsync()).State);
        Assert.Null(svc.ReadyVersion);

        engine.DownloadError = null;
        Assert.Equal(UpdateState.Ready, (await svc.CheckAsync()).State);
    }

    [Fact]
    public async Task Development_copy_never_reads_the_feed()
    {
        using var t = new P2Temp();
        var (svc, engine, _, _) = Make(t, t.Sub("feed"));
        engine.IsInstalled = false;
        Assert.Equal(UpdateState.NotInstalled, (await svc.CheckAsync()).State);
        Assert.Empty(engine.Plans);
    }

    [Fact]
    public async Task Channel_switch_is_used_on_the_next_check()
    {
        using var t = new P2Temp();
        var (svc, engine, store, _) = Make(t, t.Sub("feed"));
        var s = store.Load();
        s.Channel = "stable";
        store.Save(s);
        await svc.CheckAsync();
        Assert.Equal("stable", engine.Plans[^1].Channel);
        Assert.False(engine.Plans[^1].Prerelease);
    }

    [Fact]
    public void Unreachable_detection_looks_through_wrappers()
    {
        Assert.True(UpdateService.IsUnreachable(new InvalidOperationException("x", new IOException("y"))));
        Assert.False(UpdateService.IsUnreachable(new InvalidOperationException("bad feed json")));
    }

    [Fact]
    public async Task Update_loop_checks_at_startup_then_waits_the_scheduled_interval()
    {
        using var t = new P2Temp();
        var updates = new FakeUpdates { Next = new(UpdateState.Unreachable, "offline") };
        using var sp = AppServices.Build(new JsonSettingsStore(t.Sub("settings")),
            s => { s.AddSingleton<IUpdateService>(updates); s.AddSingleton<IDialogService>(new FakeDialogs()); });
        var vm = sp.GetRequiredService<MainViewModel>();

        using var cts = new CancellationTokenSource();
        var waits = new List<TimeSpan>();
        Task Delay(TimeSpan d, CancellationToken ct)
        {
            waits.Add(d);
            updates.Next = new(UpdateState.UpToDate, "up to date");
            if (waits.Count == 2) cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        await vm.RunUpdateLoopAsync(Delay, cts.Token).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, updates.Checks);
        Assert.Equal([UpdateSchedule.Retry, UpdateSchedule.Normal], waits);
        Assert.False(vm.UpdateAvailable); // feed problems never show in the status bar
        Assert.Equal("", vm.UpdateText);

        vm.ShowWhatsNew("0.3.1", "- Faster review");
        Assert.Equal("What's new in Edge Kit 0.3.1", vm.WhatsNewTitle);
        Assert.Equal("- Faster review", vm.WhatsNewText);
        vm.DismissWhatsNewCommand.Execute(null);
        Assert.Equal("", vm.WhatsNewText);
    }

    [Fact]
    public void Whats_new_shows_once_after_an_update_and_never_on_first_run()
    {
        using var t = new P2Temp();
        var store = new JsonSettingsStore(t.Sub("settings"));
        var app = t.Sub("app");
        File.WriteAllText(Path.Combine(app, WhatsNew.FileName), "- Hyperlinker output fixed\n");

        Assert.Null(WhatsNew.Take(store, "0.3.0-beta.1", app)); // fresh install
        Assert.Null(WhatsNew.Take(store, "0.3.0-beta.1", app)); // same version again
        Assert.Equal("- Hyperlinker output fixed", WhatsNew.Take(store, "0.3.0-beta.2", app));
        Assert.Null(WhatsNew.Take(store, "0.3.0-beta.2", app)); // once only

        File.Delete(Path.Combine(app, WhatsNew.FileName));
        Assert.Null(WhatsNew.Take(store, "0.3.0", app)); // no notes shipped: nothing to show
    }

    [Fact]
    public void Input_labels_are_the_tools_own_with_a_separate_optional_tag()
    {
        var dialogs = new FakeDialogs();
        var optional = new InputRowViewModel(
            new InputSpec("shop", "Shop drawing set (PDF, optional)", [".pdf"], FolderStandard.ShopPdf, "*.pdf", Required: false),
            dialogs, new FakeDiagnostics());
        Assert.Equal("Shop drawing set (PDF, optional)", optional.Label);
        Assert.True(optional.IsOptional);
        Assert.Equal("Accepts .pdf", optional.AcceptsText);

        var required = new InputRowViewModel(new InputSpec("arch", "Arch set", [".pdf"], FolderStandard.ArchPdfs, "*.pdf"),
            dialogs, new FakeDiagnostics());
        Assert.Equal("Arch set", required.Label);
        Assert.False(required.IsOptional);
    }
}
