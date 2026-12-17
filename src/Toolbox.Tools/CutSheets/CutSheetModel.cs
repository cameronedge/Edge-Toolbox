using System.Globalization;
using System.Text.RegularExpressions;
using Toolbox.Core;
using Toolbox.Documents;

namespace Toolbox.Tools.CutSheets;

/// <summary>Item categories and where their sheets go (docs/01-SPEC.md 5.1 stage 6).</summary>
public static class CutSheetCategories
{
    /// <summary>"Materials", "material", "Finishes" -> "Material"; "Appliances" -> "Appliance"; else "Hardware" / "Plumbing".</summary>
    public static string Normalize(string? category)
    {
        var c = (category ?? "").Trim().ToUpperInvariant();
        if (c.StartsWith("MATERIAL", StringComparison.Ordinal) || c.StartsWith("FINISH", StringComparison.Ordinal)) return "Material";
        if (c.StartsWith("APPLIANCE", StringComparison.Ordinal)) return "Appliance";
        if (c.StartsWith("PLUMBING", StringComparison.Ordinal)) return "Plumbing";
        return "Hardware";
    }

    /// <summary>FolderStandard key of the output subfolder.</summary>
    public static string FolderKey(string category) => Normalize(category) switch
    {
        "Material" => FolderStandard.MhMaterialData,
        "Appliance" or "Plumbing" => FolderStandard.MhAppliancesPlumbing,
        _ => FolderStandard.MhHardwareCutsheets,
    };

    /// <summary>Materials submittal vs Hardware submittal (hardware, appliances and plumbing).</summary>
    public static bool IsMaterial(string category) => Normalize(category) == "Material";

    /// <summary>"HW-2" before "HW-10": digit runs compared by value.</summary>
    public static string NaturalKey(string tag) =>
        Regex.Replace((tag ?? "").ToUpperInvariant(), @"\d+", m => m.Value.PadLeft(10, '0'));

    public static bool IsPleaseSpecify(CutSheetItem i) =>
        new[] { i.Mfr, i.Model, i.Title }.Any(v => (v ?? "").Contains("PLEASE SPECIFY", StringComparison.OrdinalIgnoreCase));

    /// <summary>File-name safe (keeps spaces, &amp;, parentheses and dashes like the entry DWG names).</summary>
    public static string SafeFileName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string((name ?? "").Select(c => bad.Contains(c) ? '-' : c).ToArray()).Trim().TrimEnd('.');
        return s.Length == 0 ? "item" : s;
    }
}

/// <summary>Kept-pages spec ("1", "1-2", "1,3"; blank = all), 1-based like the skill.</summary>
public static class PageSpec
{
    public static IReadOnlyList<int> Parse(string? spec, int pageCount)
    {
        if (string.IsNullOrWhiteSpace(spec)) return Enumerable.Range(1, pageCount).ToList();
        var list = new List<int>();
        foreach (var part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var m = Regex.Match(part, @"^(\d+)\s*-\s*(\d+)$");
            if (m.Success)
            {
                int a = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), b = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                for (int p = Math.Min(a, b); p <= Math.Max(a, b); p++) list.Add(p);
            }
            else if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var p)) list.Add(p);
        }
        return list.Where(p => p >= 1 && p <= pageCount).Distinct().ToList();
    }
}

/// <summary>An explicit highlight box on kept page N (1-based), as fractions of the page.</summary>
public readonly record struct HighlightBox(int Page, double X, double Y, double W, double H);

/// <summary>
/// The Highlight column: "" = automatic, "none", "TERM;TERM", or "pN:x,y,w,h" boxes (page fractions), mixed with ';'.
/// </summary>
public sealed record HighlightSpec(bool None, IReadOnlyList<string> Terms, IReadOnlyList<HighlightBox> Boxes)
{
    public bool IsAuto => !None && Terms.Count == 0 && Boxes.Count == 0;

    public static HighlightSpec Parse(string? s)
    {
        s = (s ?? "").Trim();
        if (s.Equals("none", StringComparison.OrdinalIgnoreCase)) return new(true, [], []);
        var terms = new List<string>();
        var boxes = new List<HighlightBox>();
        foreach (var e0 in s.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var m = Regex.Match(e0, @"^p(\d+):\s*([\d.]+),\s*([\d.]+),\s*([\d.]+),\s*([\d.]+)$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                double D(int g) => double.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture);
                boxes.Add(new HighlightBox(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), D(2), D(3), D(4), D(5)));
            }
            else if (!e0.Equals("none", StringComparison.OrdinalIgnoreCase)) terms.Add(e0);
        }
        return new(false, terms, boxes);
    }

    /// <summary>Model split on / , ; into search terms (the skill's automatic highlight).</summary>
    public static IReadOnlyList<string> ModelTerms(string? model) =>
        (model ?? "").Split(['/', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length > 0 && !t.Contains("PLEASE SPECIFY", StringComparison.OrdinalIgnoreCase)).ToList();
}

/// <summary>A place a term was found: page index within the KEPT pages (0-based), box in source-page points (top-left).</summary>
public sealed record TermHit(string Term, int KeptIndex, RectPt Box);

/// <summary>
/// Finds model numbers in page words (PdfPig text or OCR), the same way the skill's Find-OcrTerm does:
/// case and punctuation ignored, a term may span up to 4 neighbouring words on a line, and a word may carry a
/// 1-2 letter suffix (8450FMB matches 8450FM).
/// </summary>
public static class TermFinder
{
    public static IEnumerable<(string Term, RectPt Box)> Find(IReadOnlyList<PdfWord> words, IReadOnlyList<string> terms)
    {
        var keys = terms.Select(t => (Term: t, Key: CutSheetLibrary.Norm(t))).Where(k => k.Key.Length > 0).ToList();
        if (keys.Count == 0 || words.Count == 0) yield break;
        foreach (var line in Lines(words))
        {
            for (int i = 0; i < line.Count; i++)
            {
                var acc = "";
                for (int j = i; j < Math.Min(line.Count, i + 4); j++)
                {
                    acc += CutSheetLibrary.Norm(line[j].Text);
                    var hit = keys.FirstOrDefault(k => acc == k.Key ||
                        (acc.StartsWith(k.Key, StringComparison.Ordinal) && acc.Length - k.Key.Length is 1 or 2 && acc[k.Key.Length..].All(char.IsAsciiLetter)));
                    if (hit.Key is null) continue;
                    var span = line.Skip(i).Take(j - i + 1).ToList();
                    double x1 = span.Min(w => w.Box.X), y1 = span.Min(w => w.Box.Y);
                    double x2 = span.Max(w => w.Box.X + w.Box.W), y2 = span.Max(w => w.Box.Y + w.Box.H);
                    yield return (hit.Term, new RectPt(x1, y1, x2 - x1, y2 - y1));
                    break;
                }
            }
        }
    }

    /// <summary>
    /// The single most prominent hit: the tallest text (more than 10% taller wins), ties go to the earlier page,
    /// then the higher spot on the page.
    /// </summary>
    public static TermHit? MostProminent(IEnumerable<TermHit> hits)
    {
        TermHit? best = null;
        foreach (var h in hits)
        {
            if (best is null) { best = h; continue; }
            double bh = best.Box.H, hh = h.Box.H;
            if (hh > bh * 1.1) best = h;
            else if (Math.Abs(hh - bh) <= bh * 0.1 &&
                     (h.KeptIndex < best.KeptIndex || (h.KeptIndex == best.KeptIndex && h.Box.Y < best.Box.Y))) best = h;
        }
        return best;
    }

    /// <summary>Groups words into reading lines (vertical centre within half a word height), left to right.</summary>
    internal static List<List<PdfWord>> Lines(IReadOnlyList<PdfWord> words)
    {
        var lines = new List<(double Cy, double H, List<PdfWord> Words)>();
        foreach (var w in words.OrderBy(w => w.Box.Y + w.Box.H / 2).ThenBy(w => w.Box.X))
        {
            double cy = w.Box.Y + w.Box.H / 2;
            var line = lines.FirstOrDefault(l => Math.Abs(l.Cy - cy) <= Math.Max(l.H, w.Box.H) * 0.5);
            if (line.Words is null) lines.Add((cy, w.Box.H, [w]));
            else line.Words.Add(w);
        }
        return lines.Select(l => l.Words.OrderBy(w => w.Box.X).ToList()).ToList();
    }
}

/// <summary>Header strip text (every page).</summary>
public sealed record SheetHeader(string Tag, string Title, string Mfr, string Model, string Finish, string Project, string Category);
