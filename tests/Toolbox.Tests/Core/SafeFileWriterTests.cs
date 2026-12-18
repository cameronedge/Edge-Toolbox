using System.Text;
using Toolbox.Core;

namespace Toolbox.Tests.Core;

public sealed class SafeFileWriterTests : IDisposable
{
    private readonly TempDir _dir = new("sfw");
    private readonly TempDir _work = new("sfw-work");
    private static readonly DateTime Fixed = new(2026, 12, 17, 14, 5, 30);
    private readonly SafeFileWriter _writer = new(() => Fixed);

    public void Dispose() { _dir.Dispose(); _work.Dispose(); }

    private string Temp(string content) => _work.File(Guid.NewGuid().ToString("N") + ".tmp", content);

    [Fact]
    public async Task NewFile_IsPlaced_WithoutArchive()
    {
        var target = _dir.Combine("Sub", "new.txt");
        var tmp = Temp("hello");

        var r = await _writer.CommitAsync(tmp, target);

        Assert.Equal(target, r.TargetPath);
        Assert.Null(r.ArchivedTo);
        Assert.Equal("hello", File.ReadAllText(target));
        Assert.False(File.Exists(tmp)); // moved, not copied
        Assert.False(Directory.Exists(_dir.Combine("Sub", "Archive")));
    }

    [Fact]
    public async Task Replace_ArchivesOriginal_WithStampedName()
    {
        var target = _dir.File("Materials.xlsx", "v1");

        var r = await _writer.CommitAsync(Temp("v2"), target);

        var expected = _dir.Combine("Archive", "Materials (archived 2026-12-17 1405).xlsx");
        Assert.Equal(expected, r.ArchivedTo);
        Assert.Equal("v1", File.ReadAllText(expected));
        Assert.Equal("v2", File.ReadAllText(target));
    }

    [Fact]
    public async Task SecondReplace_InSameMinute_GetsNumberedArchive()
    {
        var target = _dir.File("Finish Schedule.dwg", "v1");

        var r1 = await _writer.CommitAsync(Temp("v2"), target);
        var r2 = await _writer.CommitAsync(Temp("v3"), target);
        var r3 = await _writer.WriteAllBytesAsync(target, Encoding.UTF8.GetBytes("v4"));

        Assert.EndsWith("Finish Schedule (archived 2026-12-17 1405).dwg", r1.ArchivedTo);
        Assert.EndsWith("Finish Schedule (archived 2026-12-17 1405) (2).dwg", r2.ArchivedTo);
        Assert.EndsWith("Finish Schedule (archived 2026-12-17 1405) (3).dwg", r3.ArchivedTo);
        Assert.Equal("v1", File.ReadAllText(r1.ArchivedTo!));
        Assert.Equal("v2", File.ReadAllText(r2.ArchivedTo!));
        Assert.Equal("v3", File.ReadAllText(r3.ArchivedTo!));
        Assert.Equal("v4", File.ReadAllText(target));
    }

    [Fact]
    public async Task OpenTarget_SavesDatedCopy_AndLeavesOriginalUntouched()
    {
        var target = _dir.File("open.xlsx", "original");
        var tmp = Temp("new");
        WriteResult r;

        using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None))
            r = await _writer.CommitAsync(tmp, target);

        Assert.Equal("original", File.ReadAllText(target));
        Assert.Equal(target, r.CopyOf);
        Assert.Null(r.ArchivedTo);
        Assert.EndsWith("open (copy 2026-12-17 1405).xlsx", r.TargetPath);
        Assert.Equal("new", File.ReadAllText(r.TargetPath));
        Assert.False(Directory.Exists(_dir.Combine("Archive")) && Directory.EnumerateFiles(_dir.Combine("Archive")).Any());
        Assert.Equal(2, Directory.GetFiles(_dir.Path).Length); // original + copy, no staging leftovers
    }

    [Fact]
    public async Task OpenTarget_CrossVolumePath_SavesCopy_AndNumbersRepeatCopies()
    {
        var w = new SafeFileWriter(() => Fixed) { ForceCrossVolume = true };
        var target = _dir.File("open.pdf", "original");
        WriteResult r1, r2;

        using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            r1 = await w.CommitAsync(Temp("v1"), target);
            r2 = await w.WriteAllBytesAsync(target, "v2"u8.ToArray());
        }

        Assert.Equal("original", File.ReadAllText(target));
        Assert.EndsWith("open (copy 2026-12-17 1405).pdf", r1.TargetPath);
        Assert.EndsWith("open (copy 2026-12-17 1405) (2).pdf", r2.TargetPath);
        Assert.Equal("v1", File.ReadAllText(r1.TargetPath));
        Assert.Equal("v2", File.ReadAllText(r2.TargetPath));
        Assert.Equal(3, Directory.GetFiles(_dir.Path).Length);
        Assert.False((File.GetAttributes(r1.TargetPath) & FileAttributes.Hidden) != 0);
    }

    [Fact]
    public async Task CrossVolumePath_CopiesViaStaging_AndArchives()
    {
        var w = new SafeFileWriter(() => Fixed) { ForceCrossVolume = true };
        var target = _dir.File("a.txt", "old");
        var tmp = Temp("new");

        var r = await w.CommitAsync(tmp, target);

        Assert.Equal("new", File.ReadAllText(target));
        Assert.False(File.GetAttributes(target).HasFlag(FileAttributes.Hidden));
        Assert.Equal("old", File.ReadAllText(r.ArchivedTo!));
        Assert.Equal([target], Directory.GetFiles(_dir.Path)); // staging renamed away
        Assert.True(File.Exists(tmp)); // source copy stays in the work folder (workspace cleans it)
    }

    [Fact]
    public async Task ReadOnlyTarget_IsArchived_AndReplaced()
    {
        var target = _dir.File("ro.txt", "old");
        File.SetAttributes(target, FileAttributes.ReadOnly);

        var r = await _writer.CommitAsync(Temp("new"), target);

        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal("old", File.ReadAllText(r.ArchivedTo!));
        Assert.True(File.GetAttributes(r.ArchivedTo!).HasFlag(FileAttributes.ReadOnly)); // archived as it was
    }

    [Fact]
    public async Task WriteAllBytes_NewAndReplace()
    {
        var target = _dir.Combine("_Toolbox", "rules.json");
        var r1 = await _writer.WriteAllBytesAsync(target, "{}"u8.ToArray());
        var r2 = await _writer.WriteAllBytesAsync(target, "{\"a\":1}"u8.ToArray());

        Assert.Null(r1.ArchivedTo);
        Assert.NotNull(r2.ArchivedTo);
        Assert.Equal("{\"a\":1}", File.ReadAllText(target));
        Assert.False(File.GetAttributes(target).HasFlag(FileAttributes.Hidden));
        Assert.Single(Directory.GetFiles(_dir.Combine("_Toolbox")));
    }

    [Fact]
    public async Task MissingTemp_Throws()
    {
        await Assert.ThrowsAsync<SafeWriteException>(() => _writer.CommitAsync(_work.Combine("nope.tmp"), _dir.Combine("x.txt")));
    }

    [Fact]
    public async Task TargetIsFolder_Throws()
    {
        Directory.CreateDirectory(_dir.Combine("folder"));
        await Assert.ThrowsAsync<SafeWriteException>(() => _writer.CommitAsync(Temp("x"), _dir.Combine("folder")));
    }

    [Fact]
    public async Task ArchivePathFor_KeepsExtensionAndDots()
    {
        var target = _dir.File("WACC - Door Schedule.v2.xlsx", "x");
        Assert.Equal(_dir.Combine("Archive", "WACC - Door Schedule.v2 (archived 2026-12-17 1405).xlsx"), _writer.ArchivePathFor(target));
        await Task.CompletedTask;
    }
}
