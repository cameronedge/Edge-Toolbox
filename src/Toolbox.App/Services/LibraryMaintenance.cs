using Toolbox.Tools.CutSheets;

namespace Toolbox.App.Services;

/// <summary>What an import of an old library would do (read only; nothing is written).</summary>
public sealed record LibraryImportPlan(
    string SourceRoot,
    string TargetRoot,
    IReadOnlyList<string> WouldAdd,
    IReadOnlyList<string> AlreadyRegistered,
    IReadOnlyList<string> SkippedExisting,
    IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> MissingFiles)
{
    public bool HasWork => WouldAdd.Count > 0;

    public string Summary =>
        $"{WouldAdd.Count} to add, {SkippedExisting.Count} already in the library (skipped), " +
        $"{Conflicts.Count} conflict(s), {MissingFiles.Count} missing file(s)." +
        (AlreadyRegistered.Count > 0 ? $" {AlreadyRegistered.Count} of the additions are files already copied by hand (only the index row is added)." : "");

    /// <summary>Text for the confirm dialog / status, at most <paramref name="max"/> lines per list.</summary>
    public string Details(int max = 15)
    {
        var sb = new System.Text.StringBuilder();
        void Section(string title, IReadOnlyList<string> items)
        {
            if (items.Count == 0) return;
            sb.AppendLine($"{title} ({items.Count}):");
            foreach (var i in items.Take(max)) sb.AppendLine("  " + i);
            if (items.Count > max) sb.AppendLine($"  … and {items.Count - max} more");
        }
        Section("Would add", WouldAdd);
        Section("Conflicts (not imported, never overwritten)", Conflicts);
        Section("Missing in the old library (not imported)", MissingFiles);
        Section("Already in the library (skipped)", SkippedExisting);
        return sb.ToString().TrimEnd();
    }
}

/// <summary>One AI GEN library entry that still needs a manufacturer PDF.</summary>
public sealed record AiGenEntry(string Key, string Manufacturer, string Model, string Description, string Category, string Added, string File);

/// <summary>
/// Admin › Library helpers. The dry run mirrors <see cref="LibraryImporter.ImportAsync"/>'s rules (additive only:
/// existing keys skipped, a different file at the target path is a conflict, a missing source file is reported),
/// so the admin sees the result before anything is copied.
/// </summary>
public static class LibraryMaintenance
{
    public static LibraryImportPlan PlanImport(string oldRoot, string newRoot)
    {
        if (!File.Exists(Path.Combine(oldRoot, CutSheetLibrary.IndexFile)))
            throw new FileNotFoundException($"No {CutSheetLibrary.IndexFile} in \"{oldRoot}\". Pick the old library's folder (the one with {CutSheetLibrary.IndexFile}).");
        if (string.Equals(Path.GetFullPath(oldRoot).TrimEnd('\\'), Path.GetFullPath(newRoot).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The old library and the configured library are the same folder.");

        var src = CutSheetLibrary.Load(oldRoot);
        var dst = CutSheetLibrary.Load(newRoot);
        var add = new List<string>();
        var registered = new List<string>();
        var skipped = new List<string>();
        var conflicts = new List<string>();
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in src.Entries)
        {
            if (dst.Find(e.Key) is not null || seen.Contains(e.Key)) { skipped.Add(e.Key); continue; }
            var from = src.FullPath(e);
            var to = Path.Combine(newRoot, e.File);
            if (!File.Exists(from)) { missing.Add($"{e.Key}: {e.File}"); continue; }
            if (File.Exists(to))
            {
                if (!SameContent(from, to)) { conflicts.Add($"{e.Key}: {e.File} already exists with different content"); continue; }
                registered.Add(e.Key);
            }
            seen.Add(e.Key);
            add.Add(e.Key);
        }
        return new LibraryImportPlan(oldRoot, newRoot, add, registered, skipped, conflicts, missing);
    }

    /// <summary>AI GEN entries with no manufacturer (MFR) entry for the same manufacturer + model.</summary>
    public static IReadOnlyList<AiGenEntry> AiGenNeedingPdf(string libraryRoot)
    {
        var lib = CutSheetLibrary.Load(libraryRoot);
        var mfr = lib.Entries.Where(e => !e.IsAi)
            .Select(e => (CutSheetLibrary.Norm(e.Manufacturer), CutSheetLibrary.Norm(e.Model)))
            .Where(k => k.Item2.Length > 0)
            .ToHashSet();
        return lib.Entries
            .Where(e => e.IsAi && !mfr.Contains((CutSheetLibrary.Norm(e.Manufacturer), CutSheetLibrary.Norm(e.Model))))
            .OrderBy(e => e.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Manufacturer, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Model, StringComparer.OrdinalIgnoreCase)
            .Select(e => new AiGenEntry(e.Key, e.Manufacturer, e.Model, e.Description, e.Category, e.Added, e.File))
            .ToList();
    }

    private static bool SameContent(string a, string b)
    {
        var fa = new FileInfo(a);
        var fb = new FileInfo(b);
        if (fa.Length != fb.Length) return false;
        return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
    }
}
