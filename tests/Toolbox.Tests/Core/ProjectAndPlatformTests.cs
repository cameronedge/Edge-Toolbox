using Toolbox.Core;

namespace Toolbox.Tests.Core;

public sealed class ProjectAndPlatformTests : IDisposable
{
    private const string FixtureRoot = @"C:\dev\Toolbox-fixtures\WACC";
    private readonly TempDir _dir = new("proj");
    public void Dispose() => _dir.Dispose();

    [Fact]
    public void TryOpen_FindsRoot_FromRootSubfolderOrFile()
    {
        var root = _dir.Combine("Waldorf Astoria Cherry Creek");
        var file = _dir.File(@"Waldorf Astoria Cherry Creek\Drafting\8 Narratives\n.xlsx", "x");

        Assert.Equal(root, ProjectLocator.TryOpen(root)!.Root);
        Assert.Equal("Waldorf Astoria Cherry Creek", ProjectLocator.TryOpen(root + "\\")!.Name);
        Assert.Equal(root, ProjectLocator.TryOpen(Path.GetDirectoryName(file))!.Root);
        Assert.Equal(root, ProjectLocator.TryOpen(file)!.Root);
        Assert.Equal(root, ProjectLocator.TryOpen($"\"{root}\"")!.Root);
    }

    [Fact]
    public void TryOpen_NotAProject_ReturnsNull()
    {
        Assert.Null(ProjectLocator.TryOpen(_dir.Path));
        Assert.Null(ProjectLocator.TryOpen(_dir.Combine("missing")));
        Assert.Null(ProjectLocator.TryOpen(""));
        Assert.Null(ProjectLocator.TryOpen(null));
    }

    [Fact]
    public void PathOf_UsesFolderStandard()
    {
        Directory.CreateDirectory(_dir.Combine("P", "Drafting"));
        var p = ProjectLocator.TryOpen(_dir.Combine("P"))!;
        Assert.Equal(_dir.Combine("P", "Drafting", "0 Architecturals", "WO Packages"), p.PathOf(FolderStandard.WoPackages));
        Assert.Throws<ArgumentException>(() => p.PathOf("nope"));
    }

    [Fact]
    public void EnsureStandardFolders_CreatesOnlyMissing_AndReportsThem()
    {
        _dir.File(@"P\Drafting\8 Narratives\keep.xlsx", "user file");
        Directory.CreateDirectory(_dir.Combine("P", "Drafting", "0 Architecturals", "PDFs"));
        var p = new ProjectContext(_dir.Combine("P"));

        var created = p.EnsureStandardFolders();

        var expectedCount = FolderStandard.RelativePaths.Count - 3; // Narratives, Architecturals, ArchPdfs existed
        Assert.Equal(expectedCount, created.Count);
        Assert.DoesNotContain(p.PathOf(FolderStandard.Narratives), created);
        Assert.All(FolderStandard.RelativePaths.Keys, k => Assert.True(Directory.Exists(p.PathOf(k))));
        Assert.Equal("user file", File.ReadAllText(_dir.Combine(@"P\Drafting\8 Narratives\keep.xlsx")));
        Assert.True(File.GetAttributes(p.PathOf(FolderStandard.ToolboxData)).HasFlag(FileAttributes.Hidden));
        Assert.Empty(p.EnsureStandardFolders());
        Assert.Empty(p.MissingStandardFolders());
    }

    [Fact]
    public void WaccFixture_OpensAsProject_ReadOnlyCheck()
    {
        if (!Directory.Exists(FixtureRoot)) return; // fixture not on this PC
        var p = ProjectLocator.TryOpen(Path.Combine(FixtureRoot, @"Drafting\1 Shop CAD Files\_Assets"))!;
        Assert.Equal(FixtureRoot, p.Root);
        Assert.Equal("WACC", p.Name);
        Assert.True(Directory.Exists(p.PathOf(FolderStandard.AssetsFinishes)));
        _ = p.MissingStandardFolders(); // reads only
    }

    // ---- key store ----

    [Fact]
    public void CredentialKeyStore_SetGetClear_RoundTrip()
    {
        var store = new CredentialKeyStore(new JsonSettingsStore(_dir.Path), "EdgeToolboxTest:" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Null(store.GetApiKey());
            store.SetApiKey("sk-ant-test-0123456789-é");
            Assert.Equal("sk-ant-test-0123456789-é", store.GetApiKey());
            store.SetApiKey("sk-ant-second");
            Assert.Equal("sk-ant-second", store.GetApiKey());
        }
        finally
        {
            store.ClearApiKey();
        }
        Assert.Null(store.GetApiKey());
        store.ClearApiKey(); // clearing twice is fine
    }

    [Fact]
    public void CredentialKeyStore_KeySource_StoredInSettings()
    {
        var settings = new JsonSettingsStore(_dir.Path);
        var store = new CredentialKeyStore(settings, "EdgeToolboxTest:unused");
        Assert.Equal("company", store.KeySource);
        store.KeySource = "Personal";
        Assert.Equal("personal", new CredentialKeyStore(new JsonSettingsStore(_dir.Path), "x").KeySource);
        Assert.Throws<ArgumentException>(() => store.KeySource = "shared");
        Assert.Throws<ArgumentException>(() => store.SetApiKey("  "));
        Assert.Equal("personal", new JsonSettingsStore(_dir.Path).Load().KeySource);
    }

    [Fact]
    public void KeySource_FromOlderSettingsExtra_CarriesOver()
    {
        // P0 builds wrote KeySource as an untyped extra; AppSettings.KeySource reads the same JSON name.
        var old = new JsonSettingsStore(_dir.Path);
        old.SetExtra("keysource", "personal");
        Assert.Equal("personal", new JsonSettingsStore(_dir.Path).Load().KeySource);
        Assert.Equal("personal", new CredentialKeyStore(new JsonSettingsStore(_dir.Path), "x").KeySource);
    }

    [Fact]
    public void Mask_NeverShowsKey()
    {
        Assert.Equal("sk-ant-...wxyz", CredentialKeyStore.Mask("sk-ant-api03-abcdefghijklmnopwxyz"));
        Assert.Equal("(none)", CredentialKeyStore.Mask(null));
    }

    // ---- diagnostics ----

    [Fact]
    public void AutoCadLocator_PicksNewestFull_IgnoresLt()
    {
        _dir.File(@"Autodesk\AutoCAD 2025\accoreconsole.exe", "");
        _dir.File(@"Autodesk\AutoCAD 2027\accoreconsole.exe", "");
        _dir.File(@"Autodesk\AutoCAD LT 2028\acadlt.exe", "");
        Directory.CreateDirectory(_dir.Combine("Autodesk", "AutoCAD 2029")); // no Core Console
        Assert.Equal(_dir.Combine("Autodesk", "AutoCAD 2027", "accoreconsole.exe"), AutoCadLocator.FindCoreConsole(_dir.Combine("Autodesk")));
        Assert.Null(AutoCadLocator.FindCoreConsole(_dir.Combine("nothing")));
    }

    [Fact]
    public void LtOnly_IsNotFullAutoCad()
    {
        _dir.File(@"Autodesk\AutoCAD LT 2027\acadlt.exe", "");
        var d = new Diagnostics(new JsonSettingsStore(_dir.Path), new FakeKeys(null), _dir.Combine("Autodesk"));
        Assert.False(d.IsFullAutoCadAvailable(out var p));
        Assert.Null(p);
    }

    [Fact]
    public void IsLocked_And_IsOnlineOnly()
    {
        var f = _dir.File("a.dwg", "x");
        var d = new Diagnostics(new JsonSettingsStore(_dir.Path), new FakeKeys(null));
        Assert.False(d.IsLocked(f));
        using (new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.True(d.IsLocked(f));
        Assert.False(d.IsLocked(_dir.Combine("missing.dwg")));
        Assert.False(d.IsOnlineOnly(f));
        Assert.False(d.IsOnlineOnly(_dir.Combine("missing.dwg")));
        File.SetAttributes(f, FileAttributes.Offline);
        Assert.True(d.IsOnlineOnly(f));
    }

    [Fact]
    public async Task RunAsync_ReportsEveryCheck()
    {
        var settingsStore = new JsonSettingsStore(_dir.Combine("appdata"));
        var s = settingsStore.Load();
        s.CutSheetLibrary = Directory.CreateDirectory(_dir.Combine("lib")).FullName;
        s.CompanySharedFolder = null;
        settingsStore.Save(s);
        Directory.CreateDirectory(_dir.Combine("P", "Drafting"));
        var project = new ProjectContext(_dir.Combine("P"));
        var d = new Diagnostics(settingsStore, new FakeKeys("sk-x"), _dir.Combine("Autodesk"), _dir.Combine("work"));

        var results = await d.RunAsync(project);

        Assert.True(results.Single(r => r.Check == "API key").Ok);
        Assert.False(results.Single(r => r.Check == "AutoCAD").Ok);
        Assert.False(results.Single(r => r.Check == "Project folders").Ok);
        Assert.True(results.Single(r => r.Check == "Cut sheet library").Ok);
        Assert.False(results.Single(r => r.Check == "Company shared folder").Ok);
        Assert.Contains(results, r => r.Check.StartsWith("Disk space"));
        Assert.False(Directory.Exists(project.PathOf(FolderStandard.WoPackages))); // diagnostics creates nothing
    }

    private sealed class FakeKeys(string? key) : IKeyStore
    {
        public string? GetApiKey() => key;
        public void SetApiKey(string k) { }
        public void ClearApiKey() { }
        public string KeySource { get; set; } = "company";
    }
}
