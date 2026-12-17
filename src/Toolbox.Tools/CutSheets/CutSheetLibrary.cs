using System.Globalization;
using System.Text;
using Toolbox.Core;

namespace Toolbox.Tools.CutSheets;

/// <summary>One row of library.csv. Columns the app doesn't know are kept in <see cref="Values"/> untouched.</summary>
public sealed class LibraryEntry
{
    public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

    private string Get(string c) => Values.TryGetValue(c, out var v) ? v : "";
    private void Set(string c, string? v) => Values[c] = v ?? "";

    public string Key { get => Get("Key"); set => Set("Key", value); }
    /// <summary>MFR (manufacturer PDF) or AI (AI GEN spec JSON).</summary>
    public string Type { get => Get("Type"); set => Set("Type", value); }
    public string Manufacturer { get => Get("Manufacturer"); set => Set("Manufacturer", value); }
    public string Model { get => Get("Model"); set => Set("Model", value); }
    public string Description { get => Get("Description"); set => Set("Description", value); }
    /// <summary>Library folder name: Materials | Hardware | Appliances | Plumbing.</summary>
    public string Category { get => Get("Category"); set => Set("Category", value); }
    /// <summary>Path relative to the library root, e.g. "PDFs\Hardware\KV-8450FM.pdf" or "AI\AI-X.json".</summary>
    public string File { get => Get("File"); set => Set("File", value); }
    public string SourceUrl { get => Get("SourceUrl"); set => Set("SourceUrl", value); }
    public string Pages { get => Get("Pages"); set => Set("Pages", value); }
    public string Added { get => Get("Added"); set => Set("Added", value); }
    public string Notes { get => Get("Notes"); set => Set("Notes", value); }

    public bool IsAi => string.Equals(Type.Trim(), "AI", StringComparison.OrdinalIgnoreCase);

    public LibraryEntry Clone()
    {
        var e = new LibraryEntry();
        foreach (var kv in Values) e.Values[kv.Key] = kv.Value;
        return e;
    }
}

public sealed record LibrarySearchHit(LibraryEntry Entry, double Score, double ModelScore, double MfrScore);

/// <summary>
/// The company cut sheet library (AppSettings.CutSheetLibrary), same layout as the cut-sheet-finder skill:
/// <code>
///   library.csv              Key, Type, Manufacturer, Model, Description, Category, File, SourceUrl, Pages, Added, Notes
///   PDFs\&lt;Category&gt;\&lt;Key&gt;.pdf  raw manufacturer PDFs (no header)
///   AI\&lt;Key&gt;.json           AI GEN sheet content
///   Logo\company-logo.*      submitting company's logo
/// </code>
/// library.csv is edited by people in Excel, so it is re-read on every run, unknown columns are kept, and
/// writes are additive: an index change rewrites the CSV through <see cref="ISafeFileWriter"/>, which archives the
/// previous copy; a replaced PDF/JSON is archived the same way.
/// </summary>
public sealed class CutSheetLibrary
{
    public const string IndexFile = "library.csv";
    public static readonly IReadOnlyList<string> StandardColumns =
        ["Key", "Type", "Manufacturer", "Model", "Description", "Category", "File", "SourceUrl", "Pages", "Added", "Notes"];

    private CutSheetLibrary(string root, List<string> columns, List<LibraryEntry> entries)
    {
        Root = root;
        Columns = columns;
        Entries = entries;
    }

    public string Root { get; }
    /// <summary>Header in file order: the standard columns plus any the users added.</summary>
    public List<string> Columns { get; }
    public List<LibraryEntry> Entries { get; }

    public string IndexPath => Path.Combine(Root, IndexFile);

    /// <summary>Reads library.csv (missing file = empty library with the standard header).</summary>
    public static CutSheetLibrary Load(string root)
    {
        var path = Path.Combine(root, IndexFile);
        if (!System.IO.File.Exists(path)) return new CutSheetLibrary(root, [.. StandardColumns], []);
        string text;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var r = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            text = r.ReadToEnd();
        return Parse(root, text);
    }

    public static CutSheetLibrary Parse(string root, string csvText)
    {
        var rows = Csv.Parse(csvText);
        if (rows.Count == 0) return new CutSheetLibrary(root, [.. StandardColumns], []);
        var header = rows[0].Select(h => h.Trim()).ToList();
        var columns = new List<string>(header);
        foreach (var c in StandardColumns)
            if (!columns.Contains(c, StringComparer.OrdinalIgnoreCase)) columns.Add(c);
        var entries = new List<LibraryEntry>();
        foreach (var r in rows.Skip(1))
        {
            var e = new LibraryEntry();
            for (int i = 0; i < header.Count; i++)
                if (header[i].Length > 0 && !e.Values.ContainsKey(header[i])) e.Values[header[i]] = i < r.Count ? r[i] : "";
            if (string.IsNullOrWhiteSpace(e.Key)) continue;
            entries.Add(e);
        }
        return new CutSheetLibrary(root, columns, entries);
    }

    public string ToCsv() => Csv.Write(Columns,
        Entries.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
               .Select(e => (IReadOnlyList<string>)Columns.Select(c => e.Values.TryGetValue(c, out var v) ? v : "").ToList()));

    public LibraryEntry? Find(string? key) =>
        string.IsNullOrWhiteSpace(key) ? null : Entries.FirstOrDefault(e => string.Equals(e.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));

    public string FullPath(LibraryEntry e) => Path.GetFullPath(Path.Combine(Root, Path.Join(e.File.Split('/'))));

    /// <summary>The submitting company's logo: Logo\company-logo.(png|jpg|jpeg|gif), else the old layout's sibling Logo folder.</summary>
    public string? LogoFile()
    {
        foreach (var dir in new[] { Path.Combine(Root, "Logo"), Path.Combine(Path.GetDirectoryName(Path.GetFullPath(Root).TrimEnd('\\')) ?? Root, "Logo") })
        {
            if (!Directory.Exists(dir)) continue;
            var f = Directory.EnumerateFiles(dir, "company-logo.*")
                .FirstOrDefault(p => Path.GetExtension(p).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif");
            if (f is not null) return f;
        }
        return null;
    }

    /// <summary>Item category (Material | Hardware | Appliance | Plumbing) to the library folder name.</summary>
    public static string LibraryCategory(string itemCategory) => CutSheetCategories.Normalize(itemCategory) switch
    {
        "Material" => "Materials",
        "Appliance" => "Appliances",
        "Plumbing" => "Plumbing",
        _ => "Hardware",
    };

    /// <summary>A key not used yet: "&lt;stem&gt;", then "&lt;stem&gt;-2", ...</summary>
    public string UniqueKey(string stem)
    {
        stem = SanitizeKey(stem);
        if (stem.Length == 0) stem = "ITEM";
        var k = stem;
        for (int n = 2; Find(k) is not null; n++) k = $"{stem}-{n}";
        return k;
    }

    public static string SanitizeKey(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in (s ?? "").ToUpperInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch == '.') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-', '.');
    }

    /// <summary>Key stem for a new entry, e.g. "KNAPE & VOGT" + "8450FM" -> "KNAPE-8450FM".</summary>
    public static string KeyStem(string mfr, string model, bool ai)
    {
        var first = Words(mfr).FirstOrDefault() ?? "GEN";
        var m = SanitizeKey(model);
        var stem = m.Length > 0 ? $"{first}-{m}" : $"{first}-{SanitizeKey(string.Join(" ", Words(mfr).Skip(1).Take(2)))}";
        return (ai ? "AI-" : "") + stem.Trim('-');
    }

    // ---------------- search ----------------

    /// <summary>
    /// Ranks entries for an item: the model carries most of the weight (exact, prefix such as 8450FMB vs 8450FM,
    /// or one edit away), then the manufacturer, then description words. An entry whose Model lists several
    /// models ("953 / 954 / 961") matches any of them. Manufacturer (MFR) entries sort before AI entries
    /// whenever they pass the threshold.
    /// </summary>
    public IReadOnlyList<LibrarySearchHit> Search(string? mfr, string? model, string? description = null, int max = 10)
    {
        var itemModel = Norm(model);
        var mfrWords = Words(mfr).Where(w => !StopWords.Contains(w)).ToList();
        var descWords = Words(description).Where(w => w.Length > 2 && !StopWords.Contains(w)).ToHashSet();
        var hits = new List<LibrarySearchHit>();
        foreach (var e in Entries)
        {
            double ms = 0;
            if (itemModel.Length > 0)
            {
                foreach (var cand in ModelVariants(e.Model).Concat(ModelVariants(e.Key)))
                    ms = Math.Max(ms, ModelSimilarity(itemModel, cand));
            }
            var eMfr = Words(e.Manufacturer).Concat(Words(e.Key)).Where(w => !StopWords.Contains(w)).ToHashSet();
            double fs = mfrWords.Count == 0 ? 0 : mfrWords.Count(w => eMfr.Any(x => WordMatch(w, x))) / (double)mfrWords.Count;
            var eDesc = Words(e.Description).Concat(Words(e.Model)).ToHashSet();
            double ds = descWords.Count == 0 ? 0 : descWords.Count(w => eDesc.Contains(w)) / (double)descWords.Count;
            double score = itemModel.Length > 0 ? 0.6 * ms + 0.3 * fs + 0.1 * ds : 0.5 * fs + 0.5 * ds;
            if (score <= 0) continue;
            hits.Add(new LibrarySearchHit(e, Math.Round(score, 4), ms, fs));
        }
        return hits.OrderByDescending(h => IsMatch(h, itemModel.Length > 0))
                   .ThenBy(h => h.Entry.IsAi)
                   .ThenByDescending(h => h.Score)
                   .ThenBy(h => h.Entry.Key, StringComparer.OrdinalIgnoreCase)
                   .Take(max).ToList();
    }

    /// <summary>The library entry to use for an item, or null. Same product = model matches (and maker, if given).</summary>
    public LibrarySearchHit? BestMatch(string? mfr, string? model, string? description = null)
    {
        bool hasModel = Norm(model).Length > 0;
        var top = Search(mfr, model, description, 1).FirstOrDefault();
        return top is not null && IsMatch(top, hasModel) ? top : null;
    }

    private static bool IsMatch(LibrarySearchHit h, bool hasModel) =>
        hasModel ? h.ModelScore >= 0.7 && (h.MfrScore >= 0.5 || h.ModelScore >= 1.0) : h.Score >= 0.75 && h.MfrScore >= 0.5;

    private static readonly HashSet<string> StopWords =
        ["THE", "AND", "INC", "CO", "CORP", "CORPORATION", "COMPANY", "LLC", "LTD", "HARDWARE", "MFG", "OF", "WITH", "FOR"];

    public static IEnumerable<string> Words(string? s) =>
        System.Text.RegularExpressions.Regex.Split((s ?? "").ToUpperInvariant().Replace("&", " "), "[^A-Z0-9.]+")
             .Select(w => w.Trim('.')).Where(w => w.Length > 0);

    /// <summary>Letters and digits only, upper case ("C(2.0)" -> "C20").</summary>
    public static string Norm(string? s)
    {
        var sb = new StringBuilder();
        foreach (var ch in (s ?? "").ToUpperInvariant()) if (char.IsAsciiLetterOrDigit(ch)) sb.Append(ch);
        return sb.ToString();
    }

    private static IEnumerable<string> ModelVariants(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) yield break;
        yield return Norm(model);
        foreach (var part in model.Split(['/', ',', ';', '|'], StringSplitOptions.RemoveEmptyEntries))
        {
            var n = Norm(part);
            if (n.Length > 0) yield return n;
            // "(and 632/730)" style notes and "C(2.0) 9-30" size ranges: also try the first token
            var first = Norm(part.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault());
            if (first.Length > 0) yield return first;
        }
    }

    private static double ModelSimilarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1.0;
        var (s, l) = a.Length <= b.Length ? (a, b) : (b, a);
        // a finish / size suffix of 1-3 letters (8450FMB vs 8450FM)
        if (s.Length >= 3 && l.StartsWith(s, StringComparison.Ordinal) && l.Length - s.Length <= 3 && l[s.Length..].All(char.IsAsciiLetter)) return 0.9;
        if (s.Length >= 4 && l.StartsWith(s, StringComparison.Ordinal)) return 0.75;
        if (s.Length >= 4 && Levenshtein(a, b) <= 1) return 0.7;
        return 0;
    }

    private static bool WordMatch(string a, string b) =>
        a == b || (Math.Min(a.Length, b.Length) >= 4 && (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal)));

    private static int Levenshtein(string a, string b)
    {
        var d = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) d[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            int prev = d[0]; d[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int tmp = d[j];
                d[j] = Math.Min(Math.Min(d[j] + 1, d[j - 1] + 1), prev + (a[i - 1] == b[j - 1] ? 0 : 1));
                prev = tmp;
            }
        }
        return d[b.Length];
    }

    // ---------------- writes (additive, archived) ----------------

    /// <summary>
    /// Writes a library file (PDF or JSON) through the safe writer. An existing file is archived first.
    /// </summary>
    public Task<WriteResult> WriteFileAsync(ISafeFileWriter writer, string relativePath, byte[] data, CancellationToken ct = default) =>
        writer.WriteAllBytesAsync(Path.Combine(Root, relativePath), data, ct);

    /// <summary>
    /// Adds (or replaces, by Key) rows in library.csv. The CSV is re-read from disk first, so edits made in
    /// Excel during the run are kept; the previous CSV is archived by the safe writer. Returns null when nothing changed.
    /// </summary>
    public static async Task<WriteResult?> SaveEntriesAsync(string root, IReadOnlyList<LibraryEntry> changes, ISafeFileWriter writer, CancellationToken ct = default)
    {
        if (changes.Count == 0) return null;
        writer.EnsureFolder(root);
        var fresh = Load(root);
        foreach (var c in changes)
        {
            foreach (var col in c.Values.Keys)
                if (!fresh.Columns.Contains(col, StringComparer.OrdinalIgnoreCase)) fresh.Columns.Add(col);
            var i = fresh.Entries.FindIndex(e => string.Equals(e.Key, c.Key, StringComparison.OrdinalIgnoreCase));
            if (i >= 0)
            {
                // keep the user's extra columns on a replaced row
                var merged = fresh.Entries[i].Clone();
                foreach (var kv in c.Values) merged.Values[kv.Key] = kv.Value;
                fresh.Entries[i] = merged;
            }
            else fresh.Entries.Add(c.Clone());
        }
        return await writer.WriteAllBytesAsync(fresh.IndexPath, Csv.ToBytes(fresh.ToCsv()), ct).ConfigureAwait(false);
    }

    public static string Today() => DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
