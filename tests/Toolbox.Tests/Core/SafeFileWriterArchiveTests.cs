using Toolbox.Core;

namespace Toolbox.Tests.Core;

public class SafeFileWriterArchiveTests
{
    private static string NewDir() =>
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"tbx-arch-{Guid.NewGuid():N}")).FullName;

    [Fact]
    public async Task ArchiveAsync_moves_file_into_Archive_and_leaves_no_replacement()
    {
        var dir = NewDir();
        try
        {
            var f = Path.Combine(dir, "HW-99 OLD ENTRY.dwg");
            File.WriteAllText(f, "x");
            var w = new SafeFileWriter(() => new DateTime(2026, 12, 17, 14, 30, 0));
            var r = await w.ArchiveAsync(f);
            Assert.False(File.Exists(f));
            Assert.Equal(Path.Combine(dir, "Archive", "HW-99 OLD ENTRY (archived 2026-12-17 1430).dwg"), r.ArchivedTo);
            Assert.True(File.Exists(r.ArchivedTo));
            Assert.Equal("x", File.ReadAllText(r.ArchivedTo!));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task ArchiveAsync_refuses_locked_and_missing_files()
    {
        var dir = NewDir();
        try
        {
            var w = new SafeFileWriter();
            await Assert.ThrowsAsync<SafeWriteException>(() => w.ArchiveAsync(Path.Combine(dir, "missing.dwg")));
            var f = Path.Combine(dir, "locked.dwg");
            File.WriteAllText(f, "x");
            using (new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None))
                await Assert.ThrowsAsync<SafeWriteException>(() => w.ArchiveAsync(f));
            Assert.True(File.Exists(f));
        }
        finally { Directory.Delete(dir, true); }
    }
}
