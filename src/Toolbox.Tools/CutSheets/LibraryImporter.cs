using Toolbox.Core;

namespace Toolbox.Tools.CutSheets;

public sealed record LibraryImportReport(
    IReadOnlyList<string> Added,
    IReadOnlyList<string> SkippedExisting,
    IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> MissingFiles,
    IReadOnlyList<WriteResult> Writes);

/// <summary>
/// Copies entries from an old-format library (the skill's "Cut Sheet Finder\Database") into the company library.
/// Additive only: a Key that already exists is left alone, and a file is never overwritten. If the target file
/// name is taken by a different file, the row is reported as a conflict and not imported. Rows keep any extra
/// columns. Run from the Admin tab; the source library is only read.
/// </summary>
public static class LibraryImporter
{
    public static async Task<LibraryImportReport> ImportAsync(string oldRoot, string newRoot, ISafeFileWriter writer,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (!File.Exists(Path.Combine(oldRoot, CutSheetLibrary.IndexFile)))
            throw new FileNotFoundException($"No {CutSheetLibrary.IndexFile} in \"{oldRoot}\".");
        if (string.Equals(Path.GetFullPath(oldRoot).TrimEnd('\\'), Path.GetFullPath(newRoot).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The old and new library are the same folder.");

        var src = CutSheetLibrary.Load(oldRoot);
        var dst = CutSheetLibrary.Load(newRoot);
        writer.EnsureFolder(newRoot);
        var added = new List<LibraryEntry>();
        var addedKeys = new List<string>();
        var skipped = new List<string>();
        var conflicts = new List<string>();
        var missing = new List<string>();
        var writes = new List<WriteResult>();

        foreach (var e in src.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (dst.Find(e.Key) is not null || added.Any(a => string.Equals(a.Key, e.Key, StringComparison.OrdinalIgnoreCase)))
            {
                skipped.Add(e.Key);
                continue;
            }
            var from = src.FullPath(e);
            var to = Path.Combine(newRoot, e.File);
            if (!File.Exists(from)) { missing.Add($"{e.Key}: {e.File}"); continue; }
            var bytes = await File.ReadAllBytesAsync(from, ct).ConfigureAwait(false);
            if (File.Exists(to))
            {
                // same file already there (copied by hand): just register it; different file: never overwrite
                var existing = await File.ReadAllBytesAsync(to, ct).ConfigureAwait(false);
                if (!bytes.AsSpan().SequenceEqual(existing))
                {
                    conflicts.Add($"{e.Key}: {e.File} already exists with different content");
                    continue;
                }
            }
            else writes.Add(await writer.WriteAllBytesAsync(to, bytes, ct).ConfigureAwait(false));
            added.Add(e.Clone());
            addedKeys.Add(e.Key);
            progress?.Report($"Imported {e.Key}");
        }

        // logo: only if the new library has none
        if (dst.LogoFile() is null && src.LogoFile() is { } logo)
        {
            var to = Path.Combine(newRoot, "Logo", Path.GetFileName(logo));
            if (!File.Exists(to)) writes.Add(await writer.WriteAllBytesAsync(to, await File.ReadAllBytesAsync(logo, ct).ConfigureAwait(false), ct).ConfigureAwait(false));
        }

        // Re-check against a fresh read right before saving so a row added meanwhile is never replaced.
        var fresh = CutSheetLibrary.Load(newRoot);
        var toSave = added.Where(a => fresh.Find(a.Key) is null).ToList();
        if (await CutSheetLibrary.SaveEntriesAsync(newRoot, toSave, writer, ct).ConfigureAwait(false) is { } idx) writes.Add(idx);
        return new LibraryImportReport(toSave.Select(a => a.Key).ToList(), skipped, conflicts, missing, writes);
    }
}
