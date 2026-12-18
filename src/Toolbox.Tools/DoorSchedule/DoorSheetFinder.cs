using System.Text.RegularExpressions;
using Toolbox.Documents;
using Toolbox.Tools.Materials;

namespace Toolbox.Tools.DoorSchedule;

/// <summary>A plan page that shows door tags, with how many distinct tags it shows.</summary>
public sealed record PlanCandidate(int PageIndex, string? Sheet, string Title, int TagHits, bool Use, string Reason);

/// <summary>Where a door tag sits on a plan page (top-left points).</summary>
public sealed record TagHit(string Door, int PageIndex, string? Sheet, RectPt Box);

/// <summary>
/// Intake on <see cref="IPdfDocument"/> text, the way the skill's step 1 greps pdftotext output: the door schedule and
/// hardware set sheets ("DOOR SCHEDULE", "HARDWARE SET"), and the plan sheets that show the door tags (for handing).
/// </summary>
public static partial class DoorSheetFinder
{
    [GeneratedRegex(@"DOOR\s+SCHEDULE", RegexOptions.IgnoreCase)]
    private static partial Regex DoorScheduleRx();

    [GeneratedRegex(@"HARDWARE\s+SET", RegexOptions.IgnoreCase)]
    private static partial Regex HardwareSetRx();

    [GeneratedRegex(@"SHEET\s+INDEX|DRAWING\s+INDEX|LIST\s+OF\s+DRAWINGS", RegexOptions.IgnoreCase)]
    private static partial Regex IndexRx();

    /// <summary>Tag-like words for pre-selecting plan pages before the schedule is read ("200A", "B101A").</summary>
    [GeneratedRegex(@"^[A-Z]?\d{2,4}[A-Z]{1,2}$")]
    private static partial Regex TagLikeRx();

    public static IReadOnlyList<SheetCandidate> FindScheduleSheets(IPdfDocument doc, CancellationToken ct = default)
    {
        var result = new List<SheetCandidate>();
        for (int i = 0; i < doc.PageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            var words = doc.Words(i);
            var all = string.Join(" ", words.Select(w => w.Text));
            bool ds = DoorScheduleRx().IsMatch(all), hs = HardwareSetRx().IsMatch(all);
            if (!ds && !hs) continue;
            var lines = FinishSheetFinder.Lines(words);
            var title = lines.Where(l => DoorScheduleRx().IsMatch(l.Text) || HardwareSetRx().IsMatch(l.Text))
                .OrderByDescending(l => l.Height).Select(l => l.Text).FirstOrDefault() ?? "";
            int tags = words.Select(w => w.Text.Trim()).Where(t => TagLikeRx().IsMatch(t)).Distinct().Count();
            bool index = IndexRx().IsMatch(all);
            bool use = !index && (hs || tags >= 5);
            var reason = index ? "sheet index (mentions the schedule only)"
                : hs ? (ds ? "door schedule + hardware sets" : "hardware sets")
                : tags >= 5 ? $"door schedule ({tags} door tags)" : "mentions a door schedule but lists no doors";
            result.Add(new SheetCandidate(i, doc.SheetNumber(i), title, use, reason));
        }
        return result;
    }

    /// <summary>Tag-like words on the given pages (used before the schedule is read).</summary>
    public static IReadOnlySet<string> TagLikeWords(IPdfDocument doc, IEnumerable<int> pages) =>
        pages.SelectMany(p => doc.Words(p)).Select(w => Clean(w.Text)).Where(t => TagLikeRx().IsMatch(t)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Pages other than the schedule pages that show the tags. Pre-selected when they show 2+ distinct tags (enlarged unit
    /// plans); single-tag pages (elevations, details) are listed but not used.
    /// </summary>
    public static IReadOnlyList<PlanCandidate> FindPlanSheets(IPdfDocument doc, IReadOnlySet<string> tags, IReadOnlySet<int> exclude, CancellationToken ct = default)
    {
        var result = new List<PlanCandidate>();
        if (tags.Count == 0) return result;
        for (int i = 0; i < doc.PageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (exclude.Contains(i)) continue;
            var words = doc.Words(i);
            int hits = words.Select(w => Clean(w.Text)).Where(tags.Contains).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            if (hits == 0) continue;
            var lines = FinishSheetFinder.Lines(words);
            var title = lines.Where(l => Regex.IsMatch(l.Text, @"\bPLAN\b", RegexOptions.IgnoreCase))
                .OrderByDescending(l => l.Height).Select(l => l.Text).FirstOrDefault() ?? "";
            bool use = hits >= 2;
            result.Add(new PlanCandidate(i, doc.SheetNumber(i), title, hits, use, use ? $"{hits} door tags" : "only 1 door tag"));
        }
        return result;
    }

    /// <summary>Every place the given door tags appear as whole words on the given pages, in page order.</summary>
    public static IReadOnlyList<TagHit> FindTags(IPdfDocument doc, IEnumerable<int> pages, IEnumerable<string> doors)
    {
        var wanted = doors.Where(d => d.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hits = new List<TagHit>();
        foreach (var p in pages.Order())
        {
            var sheet = doc.SheetNumber(p);
            foreach (var w in doc.Words(p))
            {
                var t = Clean(w.Text);
                if (wanted.TryGetValue(t, out var door)) hits.Add(new TagHit(door, p, sheet, w.Box));
            }
        }
        return hits;
    }

    /// <summary>A square crop region (points) centred on a tag, clipped to the page.</summary>
    public static RectPt CropAround(RectPt tag, (double Width, double Height) page, double size = 240)
    {
        double cx = tag.X + tag.W / 2, cy = tag.Y + tag.H / 2;
        double w = Math.Min(size, page.Width), h = Math.Min(size, page.Height);
        double x = Math.Clamp(cx - w / 2, 0, page.Width - w), y = Math.Clamp(cy - h / 2, 0, page.Height - h);
        return new RectPt(x, y, w, h);
    }

    private static string Clean(string s) => s.Trim().Trim('(', ')', '[', ']', ',', '.', ';', ':');
}
