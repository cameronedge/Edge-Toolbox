using System.Text.RegularExpressions;
using Toolbox.Documents;

namespace Toolbox.Tools.Materials;

/// <summary>Which schedule a crop is for (the title text that marks it differs).</summary>
public enum ScheduleArea { Finish, Doors, HardwareSets }

/// <summary>The sheet area to tile for one schedule: the crop, or the whole table region when no schedule was found.</summary>
public sealed record ScheduleRegion(RectPt Region, bool Cropped, string Reason);

/// <summary>
/// Finds a schedule's area on a drawing sheet from the vector text, so only that area is tiled at high resolution
/// (the general notes, key plans, details and title block around it are not sent as images).
/// <list type="number">
/// <item>Schedule titles: "FINISH / ACCESSORIES SCHEDULE", "DOOR SCHEDULE" (larger than the body text, not "RE: ...")
/// or the "HARDWARE SET" box headings. A title with no table under it (a title block's sheet name) is skipped.</item>
/// <item>Text clusters: words joined when they are close (a table's rows and columns are one cluster).</item>
/// <item>The clusters under each title, then anything inside their box, any cluster that runs down beside it the way
/// a table column does (a wide table split by an empty column stays whole), the next block of the table just below
/// it and a "NOTE:" line under it.</item>
/// </list>
/// Conservative: a margin all round, and the whole table region when no title is found, the crop is tiny or the
/// schedule already fills most of the sheet. The vector text sent with door prompts is still the whole sheet.
/// </summary>
public static partial class ScheduleCrop
{
    /// <summary>A crop smaller than this share of the table region is not trusted.</summary>
    public const double MinShare = 0.01;
    /// <summary>A crop larger than this share of the table region saves too little to be worth it.</summary>
    public const double MaxShare = 0.85;
    /// <summary>Words a title's clusters must hold to count as a table (a title block's sheet name has a few).</summary>
    public const int MinTableWords = 25, MinSetWords = 12;

    [GeneratedRegex(@"\b(FINISH|ACCESSOR(Y|IES))\b.*\bSCHEDULES?\b", RegexOptions.IgnoreCase)]
    private static partial Regex FinishTitle();

    [GeneratedRegex(@"\bDOOR\s+(AND\s+FRAME\s+)?SCHEDULES?\b", RegexOptions.IgnoreCase)]
    private static partial Regex DoorTitle();

    [GeneratedRegex(@"^\W*(HARDWARE|HDW|HW)\.?\s+SET\b", RegexOptions.IgnoreCase)]
    private static partial Regex SetHeading();

    [GeneratedRegex(@"\b(RE|SEE|REFER|PER)\b|RE:", RegexOptions.IgnoreCase)]
    private static partial Regex Reference();

    public static ScheduleRegion Find(IPdfDocument doc, int page, ScheduleArea area)
    {
        var full = ScheduleTiler.TableRegion(doc, page);
        var words = doc.Words(page)
            .Where(w => w.Text.Trim().Length > 0 && Inside(Center(w.Box), full))
            .ToList();
        if (words.Count < 20) return new(full, false, "too little vector text to find the schedule");

        var lines = FinishSheetFinder.Lines(words);
        var heights = lines.Select(l => l.Height).OrderBy(x => x).ToList();
        double h = Math.Max(heights[heights.Count / 2], 1);
        var titles = lines.Where(l => IsTitle(l, area, h)).ToList();
        if (titles.Count == 0) return new(full, false, "no schedule title in the vector text");

        var comps = Clusters(words, gapX: 8 * h, gapY: 4 * h);
        var chosen = new HashSet<int>();
        int used = 0;
        foreach (var t in titles)
        {
            // the title's own cluster, plus the table header just below it
            var below = new RectPt(t.Box.X - 2 * h, t.Box.Y, t.Box.W + 4 * h, t.Box.H + 8 * h);
            var under = Enumerable.Range(0, comps.Count).Where(i => Overlaps(comps[i].Box, below)).ToList();
            if (under.Sum(i => comps[i].Words) < (area == ScheduleArea.HardwareSets ? MinSetWords : MinTableWords)) continue;
            foreach (var i in under) chosen.Add(i);
            used++;
        }
        if (chosen.Count == 0) return new(full, false, "no table under the schedule title");

        var region = Union(chosen.Select(i => comps[i].Box));
        for (bool grew = true; grew;)
        {
            grew = false;
            for (int i = 0; i < comps.Count; i++)
            {
                if (chosen.Contains(i)) continue;
                var c = comps[i];
                if (Inside(Center(c.Box), region) || IsTableColumn(c.Box, region, h) || IsSideColumn(c.Box, region, h) || IsContinuation(c, region, h))
                {
                    chosen.Add(i);
                    region = Union([region, c.Box]);
                    grew = true;
                }
            }
        }

        double pad = Math.Max(36, 4 * h);
        double x0 = Math.Max(full.X, region.X - pad), y0 = Math.Max(full.Y, region.Y - pad);
        double x1 = Math.Min(full.X + full.W, region.X + region.W + pad), y1 = Math.Min(full.Y + full.H, region.Y + region.H + pad);
        var crop = new RectPt(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
        double share = crop.W * crop.H / Math.Max(1, full.W * full.H);
        if (share < MinShare) return new(full, false, "the schedule area found was too small to trust");
        if (share > MaxShare) return new(full, false, "the schedule fills most of the sheet");
        return new(crop, true, $"cropped to {used} schedule title(s), {share:P0} of the sheet area");
    }

    private static bool IsTitle(FinishSheetFinder.TextLine l, ScheduleArea area, double medianH) => area switch
    {
        ScheduleArea.HardwareSets => SetHeading().IsMatch(l.Text),
        ScheduleArea.Doors => l.Height >= medianH * 1.2 && DoorTitle().IsMatch(l.Text) && !Reference().IsMatch(l.Text),
        _ => l.Height >= medianH * 1.2 && FinishTitle().IsMatch(l.Text) && !Reference().IsMatch(l.Text),
    };

    /// <summary>A cluster beside the region that spans most of its height: a table column split off by blank cells.</summary>
    private static bool IsTableColumn(RectPt c, RectPt region, double h)
    {
        double top = Math.Max(c.Y, region.Y), bottom = Math.Min(c.Y + c.H, region.Y + region.H);
        double overlap = bottom - top;
        if (overlap <= 0 || overlap < 0.8 * c.H || c.H < 0.4 * region.H) return false;
        double gap = c.X > region.X + region.W ? c.X - (region.X + region.W) : region.X > c.X + c.W ? region.X - (c.X + c.W) : 0;
        return gap <= 30 * h;
    }

    /// <summary>
    /// A narrow cluster just beside the region and within its height: a column of the same table whose cells sit apart
    /// (a contact column, one rep per row). Wide blocks (general notes) are left out.
    /// </summary>
    private static bool IsSideColumn(RectPt c, RectPt region, double h)
    {
        if (c.Y < region.Y || c.Y + c.H > region.Y + region.H) return false;
        if (c.W > 0.25 * region.W) return false;
        double gap = c.X > region.X + region.W ? c.X - (region.X + region.W) : region.X > c.X + c.W ? region.X - (c.X + c.W) : 0;
        return gap <= 10 * h;
    }

    /// <summary>A cluster just below the region inside its width (the next block of the same table), or a "NOTE:" line under it.</summary>
    private static bool IsContinuation(Cluster c, RectPt region, double h)
    {
        double gap = c.Box.Y - (region.Y + region.H);
        if (gap < 0) return false;
        double ox = Math.Min(c.Box.X + c.Box.W, region.X + region.W) - Math.Max(c.Box.X, region.X);
        if (ox <= 0) return false;
        if (gap <= 12 * h && ox >= 0.8 * c.Box.W) return true;
        return gap <= 25 * h && c.FirstText.TrimStart().StartsWith("NOTE", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A group of nearby words: its box, how many words, and the first word in reading order.</summary>
    public sealed record Cluster(RectPt Box, int Words, string FirstText);

    /// <summary>Groups of words whose boxes, grown by the gaps, touch (union-find).</summary>
    public static IReadOnlyList<Cluster> Clusters(IReadOnlyList<PdfWord> words, double gapX, double gapY)
    {
        int n = words.Count;
        var parent = Enumerable.Range(0, n).ToArray();
        int Root(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        // sorted by x so the inner loop stops once words are too far to the right
        var order = Enumerable.Range(0, n).OrderBy(i => words[i].Box.X).ToArray();
        for (int a = 0; a < n; a++)
        {
            var A = words[order[a]].Box;
            double right = A.X + A.W + gapX;
            for (int b = a + 1; b < n; b++)
            {
                var B = words[order[b]].Box;
                if (B.X > right) break;
                if (B.Y > A.Y + A.H + gapY || A.Y > B.Y + B.H + gapY) continue;
                int ra = Root(order[a]), rb = Root(order[b]);
                if (ra != rb) parent[ra] = rb;
            }
        }
        return Enumerable.Range(0, n).GroupBy(Root).Select(g => new Cluster(
            Union(g.Select(i => words[i].Box)), g.Count(),
            words[g.OrderBy(i => words[i].Box.Y).ThenBy(i => words[i].Box.X).First()].Text)).ToList();
    }

    private static (double X, double Y) Center(RectPt r) => (r.X + r.W / 2, r.Y + r.H / 2);

    private static bool Inside((double X, double Y) p, RectPt r) => p.X >= r.X && p.X <= r.X + r.W && p.Y >= r.Y && p.Y <= r.Y + r.H;

    private static bool Overlaps(RectPt a, RectPt b) => a.X <= b.X + b.W && b.X <= a.X + a.W && a.Y <= b.Y + b.H && b.Y <= a.Y + a.H;

    private static RectPt Union(IEnumerable<RectPt> boxes)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (var b in boxes)
        {
            x0 = Math.Min(x0, b.X); y0 = Math.Min(y0, b.Y);
            x1 = Math.Max(x1, b.X + b.W); y1 = Math.Max(y1, b.Y + b.H);
        }
        return new RectPt(x0, y0, x1 - x0, y1 - y0);
    }
}
