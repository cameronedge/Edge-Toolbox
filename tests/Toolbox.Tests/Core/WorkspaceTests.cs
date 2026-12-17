using Toolbox.Core;

namespace Toolbox.Tests.Core;

public sealed class WorkspaceTests : IDisposable
{
    private readonly TempDir _dir = new("ws");
    public void Dispose() => _dir.Dispose();

    [Fact]
    public void NewRunFolder_IsUniqueAndInsideRoot()
    {
        var clock = new DateTime(2026, 12, 17, 9, 0, 0);
        var ws = new Workspace(_dir.Path, () => clock);
        var a = ws.NewRunFolder("finish-hardware");
        var b = ws.NewRunFolder("finish-hardware");

        Assert.NotEqual(a, b);
        Assert.True(Directory.Exists(a) && Directory.Exists(b));
        Assert.StartsWith(_dir.Path, a);
        Assert.Equal("finish-hardware-20261217-090000-000", Path.GetFileName(a));
    }

    [Fact]
    public void TempFile_InRunFolder_NotCreated()
    {
        var ws = new Workspace(_dir.Path);
        var run = ws.NewRunFolder("t");
        var f = ws.TempFile(run, "pdf");
        Assert.Equal(run, Path.GetDirectoryName(f));
        Assert.EndsWith(".pdf", f);
        Assert.False(File.Exists(f));
    }

    [Fact]
    public void TempFile_OutsideWorkspace_IsRefused()
    {
        var ws = new Workspace(_dir.Combine("work"));
        Assert.Throws<InvalidOperationException>(() => ws.TempFile(_dir.Combine("elsewhere"), ".tmp"));
        Assert.Throws<InvalidOperationException>(() => ws.DeleteRunFolder(_dir.Path));
        Assert.Throws<InvalidOperationException>(() => ws.DeleteRunFolder(_dir.Combine("work")));
    }

    [Fact]
    public void CleanupOld_RemovesOnlyFoldersOlderThan7Days()
    {
        var ws = new Workspace(_dir.Path);
        var old = Directory.CreateDirectory(_dir.Combine("old-run")).FullName;
        File.WriteAllText(Path.Combine(old, "x.scr"), "x");
        var recent = Directory.CreateDirectory(_dir.Combine("recent-run")).FullName;
        var tenDaysAgo = DateTime.Now.AddDays(-10);
        Directory.SetCreationTime(old, tenDaysAgo);
        Directory.SetLastWriteTime(old, tenDaysAgo);

        var removed = ws.CleanupOld();

        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(recent));
    }

    [Fact]
    public void DeleteRunFolder_RemovesIt()
    {
        var ws = new Workspace(_dir.Path);
        var run = ws.NewRunFolder("x");
        File.WriteAllText(Path.Combine(run, "a.txt"), "a");
        ws.DeleteRunFolder(run);
        Assert.False(Directory.Exists(run));
    }
}
