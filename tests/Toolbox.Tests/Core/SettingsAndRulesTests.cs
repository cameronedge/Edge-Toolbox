using System.Text.Json.Nodes;
using Toolbox.Core;

namespace Toolbox.Tests.Core;

public sealed class SettingsAndRulesTests : IDisposable
{
    private readonly TempDir _dir = new("set");
    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Settings_MissingFile_GivesDefaults()
    {
        var s = new JsonSettingsStore(_dir.Path).Load();
        Assert.Null(s.CompanySharedFolder);
        Assert.Equal("beta", s.Channel);
        Assert.StartsWith(@"Z:\Shared\Edge", s.CutSheetLibrary);
    }

    [Fact]
    public void Settings_RoundTrip_AndExtrasSurviveSave()
    {
        var store = new JsonSettingsStore(_dir.Path);
        store.SetExtra("KeySource", "personal");
        var s = store.Load();
        s.CompanySharedFolder = @"C:\Company";
        s.RecentProjects.Add(@"C:\Projects\WACC");
        s.IsAdmin = true;
        store.Save(s);

        var again = new JsonSettingsStore(_dir.Path);
        var t = again.Load();
        Assert.Equal(@"C:\Company", t.CompanySharedFolder);
        Assert.Equal([@"C:\Projects\WACC"], t.RecentProjects);
        Assert.True(t.IsAdmin);
        Assert.Equal("personal", again.GetExtra("keysource"));
    }

    [Fact]
    public void Settings_CorruptFile_GivesDefaults_AndKeepsCopy()
    {
        File.WriteAllText(Path.Combine(_dir.Path, "settings.json"), "{ not json");
        var store = new JsonSettingsStore(_dir.Path);
        var s = store.Load();
        Assert.Equal("beta", s.Channel);
        Assert.NotNull(store.LoadWarning);
        Assert.Single(Directory.GetFiles(_dir.Path, "settings.corrupt-*.json"));
    }

    // ---- house rules ----

    private ProjectContext Project()
    {
        Directory.CreateDirectory(_dir.Combine("P", "Drafting"));
        return new ProjectContext(_dir.Combine("P"));
    }

    private void CompanyRules(string json) => _dir.File(@"Co\Toolbox Admin\house-rules.json", json);
    private void ProjectRules(string json) => _dir.File(@"P\Drafting\1 Shop CAD Files\_Assets\_Toolbox\rules.json", json);

    [Fact]
    public void Rules_NoFiles_GiveBuiltInDefaults()
    {
        var r = new HouseRulesService(() => null).ForProject(Project());
        Assert.True(r.PaintByOthers);
        Assert.Equal("PLEASE SPECIFY", r.UnknownValue);
        Assert.Equal(20, r.RowHeight);
    }

    [Fact]
    public void Rules_CompanyFile_OverridesDefaults_OnlyWherePresent()
    {
        CompanyRules("""{ "RowHeight": 22, "Extra": { "oak": "ask" } }""");
        var svc = new HouseRulesService(() => _dir.Combine("Co"));
        var r = svc.Company();
        Assert.Equal(22, r.RowHeight);
        Assert.Equal(30, r.WrappedRowHeight); // default kept
        Assert.Equal("ask", r.Extra["oak"]);
    }

    [Fact]
    public void Rules_ProjectOverrides_OnlyPresentProperties()
    {
        CompanyRules("""{ "RowHeight": 22, "UnknownValue": "PLEASE SPECIFY", "Extra": { "oak": "ask", "edge": "1MM PVC" } }""");
        var p = Project();
        ProjectRules("""
            // project tweak
            { "paintByOthers": false, "Extra": { "edge": "3MM PVC", "new": "x" } }
            """);
        var svc = new HouseRulesService(() => _dir.Combine("Co"));

        var r = svc.ForProject(p);

        Assert.False(r.PaintByOthers);          // project override (case-insensitive name)
        Assert.Equal(22, r.RowHeight);          // company
        Assert.True(r.StainTmas);               // default
        Assert.Equal("ask", r.Extra["oak"]);    // company Extra kept
        Assert.Equal("3MM PVC", r.Extra["edge"]); // Extra overridden key by key
        Assert.Equal("x", r.Extra["new"]);
        Assert.Equal(["paintByOthers", "Extra"], svc.ProjectOverrides(p));
        Assert.Empty(svc.Warnings);
    }

    [Fact]
    public void Rules_BrokenProjectFile_IsIgnoredWithWarning()
    {
        CompanyRules("""{ "RowHeight": 22 }""");
        var p = Project();
        ProjectRules("""{ "RowHeight": "tall" }""");
        var svc = new HouseRulesService(() => _dir.Combine("Co"));
        var r = svc.ForProject(p);
        Assert.Equal(22, r.RowHeight);
        Assert.Single(svc.Warnings);
    }

    [Fact]
    public async Task Rules_SaveProjectOverrides_GoesThroughSafeWriter()
    {
        var p = Project();
        var svc = new HouseRulesService(() => null);
        var w = new SafeFileWriter();
        await svc.SaveProjectOverridesAsync(p, new JsonObject { ["RowHeight"] = 25 }, w);
        var second = await svc.SaveProjectOverridesAsync(p, new JsonObject { ["RowHeight"] = 26 }, w);

        Assert.NotNull(second.ArchivedTo);
        Assert.Equal(26, svc.ForProject(p).RowHeight);
    }

    [Fact]
    public void Merge_NullOverrides_ReturnsCopy()
    {
        var b = new HouseRules { RowHeight = 21 };
        var m = HouseRulesService.Merge(b, null);
        Assert.NotSame(b, m);
        Assert.Equal(21, m.RowHeight);
    }
}
