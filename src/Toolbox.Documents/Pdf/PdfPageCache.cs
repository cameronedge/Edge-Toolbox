using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Toolbox.Documents.Pdf;

/// <summary>A straight horizontal or vertical stroke, API frame (top-left points).</summary>
public readonly record struct PageLine(double X1, double Y1, double X2, double Y2)
{
    public bool IsHorizontal => Math.Abs(Y1 - Y2) < 0.75;
    public bool IsVertical => Math.Abs(X1 - X2) < 0.75;
    public double Length => Math.Abs(X2 - X1) + Math.Abs(Y2 - Y1);
}

/// <summary>Everything parsed from one page (for the index cache).</summary>
public sealed record PageSnapshot(PageFrame Frame, IReadOnlyList<SizedWord> Words, string? SheetNumber, IReadOnlyList<PageLine> Lines);

/// <summary>
/// Disk cache of parsed pages (words, sheet numbers, long lines), keyed by the PDF's full path, size and
/// last-write time, so a second run on an unchanged 500-page set skips the text scan. Lives in the
/// Toolbox workspace (never in a project folder). A corrupt or stale file is ignored and rebuilt.
/// </summary>
public static class PdfPageCache
{
    private const int Version = 2; // 2: line segments merged

    public static string KeyOf(string pdfPath)
    {
        var fi = new FileInfo(pdfPath);
        var id = $"{fi.FullName.ToUpperInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|v{Version}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..32];
    }

    public static string FileFor(string cacheFolder, string pdfPath) =>
        Path.Combine(cacheFolder, $"{Path.GetFileNameWithoutExtension(pdfPath).Replace(' ', '_')[..Math.Min(40, Path.GetFileNameWithoutExtension(pdfPath).Length)]}-{KeyOf(pdfPath)}.idx");

    /// <summary>Loads cached pages into the document. Returns how many pages were restored (0 = no usable cache).</summary>
    public static int TryLoad(PdfFileDocument doc, string cacheFolder)
    {
        try
        {
            var file = FileFor(cacheFolder, doc.Path);
            if (!File.Exists(file)) return 0;
            using var fs = File.OpenRead(file);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var r = new BinaryReader(gz, Encoding.UTF8);
            if (r.ReadInt32() != Version) return 0;
            int count = r.ReadInt32();
            if (count != doc.PageCount) return 0;
            var snaps = new PageSnapshot[count];
            for (int i = 0; i < count; i++)
            {
                var frame = new PageFrame(r.ReadDouble(), r.ReadDouble(), r.ReadDouble(), r.ReadDouble(), r.ReadInt32());
                var sheet = r.ReadBoolean() ? r.ReadString() : null;
                int nw = r.ReadInt32();
                var words = new SizedWord[nw];
                for (int k = 0; k < nw; k++)
                    words[k] = new SizedWord(r.ReadString(), new RectPt(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()), r.ReadSingle());
                int nl = r.ReadInt32();
                var lines = new PageLine[nl];
                for (int k = 0; k < nl; k++) lines[k] = new PageLine(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                snaps[i] = new PageSnapshot(frame, words, sheet, lines);
            }
            for (int i = 0; i < count; i++) doc.Restore(i, snaps[i]);
            return count;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or EndOfStreamException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Saves every page of the document (parsing any page not parsed yet). Best effort.</summary>
    public static bool TrySave(PdfFileDocument doc, string cacheFolder)
    {
        try
        {
            Directory.CreateDirectory(cacheFolder);
            var file = FileFor(cacheFolder, doc.Path);
            var tmp = file + ".tmp";
            using (var fs = File.Create(tmp)) // safe-write-ok: index cache file in the work root (_pdf-index-cache), never a project folder
            using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
            using (var w = new BinaryWriter(gz, Encoding.UTF8))
            {
                w.Write(Version);
                w.Write(doc.PageCount);
                for (int i = 0; i < doc.PageCount; i++)
                {
                    var s = doc.Snapshot(i);
                    w.Write(s.Frame.X0); w.Write(s.Frame.Y0); w.Write(s.Frame.X1); w.Write(s.Frame.Y1); w.Write(s.Frame.Rotate);
                    w.Write(s.SheetNumber is not null);
                    if (s.SheetNumber is not null) w.Write(s.SheetNumber);
                    w.Write(s.Words.Count);
                    foreach (var x in s.Words)
                    {
                        w.Write(x.Text);
                        w.Write((float)x.Box.X); w.Write((float)x.Box.Y); w.Write((float)x.Box.W); w.Write((float)x.Box.H); w.Write((float)x.Size);
                    }
                    w.Write(s.Lines.Count);
                    foreach (var l in s.Lines) { w.Write((float)l.X1); w.Write((float)l.Y1); w.Write((float)l.X2); w.Write((float)l.Y2); }
                }
            }
            File.Move(tmp, file, overwrite: true); // safe-write-ok: replaces our own cache file in the work root
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Opens the cache (if valid) or prefetches the set and writes the cache. Returns true if the cache was used.
    /// </summary>
    public static async Task<bool> LoadOrPrefetchAsync(PdfFileDocument doc, string? cacheFolder, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        if (cacheFolder is not null && TryLoad(doc, cacheFolder) == doc.PageCount)
        {
            progress?.Report(doc.PageCount);
            return true;
        }
        await doc.PrefetchAsync(0, progress, ct).ConfigureAwait(false);
        if (cacheFolder is not null) TrySave(doc, cacheFolder);
        return false;
    }
}
