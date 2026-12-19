using System.Text.RegularExpressions;
using Toolbox.Documents;
using Toolbox.Tools.Materials;

namespace Toolbox.Tools.Scope;

/// <summary>One row of a schedule found in the vector text: its key (door number, tag), the key word's box and the row band.</summary>
public sealed record ScheduleRow(string Key, RectPt KeyBox, double Top, double Bottom, double LeadTop);

/// <summary>The rows of one schedule area: the key column(s), the row pitch and the header band above the first row.</summary>
public sealed record ScheduleRowLayout(RectPt Region, IReadOnlyList<ScheduleRow> Rows, double Pitch, double HeaderBottom, string? Problem)
{
    public bool Ok => Problem is null;
}

/// <summary>The image areas for a scoped read: row bands (or set boxes) plus headers, or the whole area when that isn't safe.</summary>
public sealed record ScopedAreas(IReadOnlyList<RectPt> Regions, bool Scoped, string Reason, IReadOnlyList<string> NotFound);

/// <summary>A hardware set box on a sheet: the set number and the box (heading and its item lines, to the next box).</summary>
public sealed record SetBox(string Number, string Heading, RectPt Box);

/// <summary>
/// Schedule rows from the vector text (PdfPig, free), so a scoped run can send only the rows Edge carries.
/// <list type="bullet">
/// <item>Key column: the column of key words (door numbers / tags) with one key per row (at least 80% distinct). A
/// schedule split into blocks has several; every band then spans the whole area width so no block is cut.</item>
/// <item>A row runs from its key down to the next key; the last row of a group runs down through its wrapped lines.
/// A row after a group break (a "LEVEL 3" sub-heading) brings the lines above it with it.</item>
/// <item>Header: everything above the first row. Bands get a margin and are merged when close.</item>
/// </list>
/// Conservative: no key column, an in-scope key printed on the sheet but not in a key column, or bands that cover most
/// of the area all fall back to the whole area.
/// </summary>
public static partial class ScheduleRows
{
    /// <summary>Bands covering more than this share of the area save too little: the whole area is sent.</summary>
    public const double MaxBandShare = 0.75;

    [GeneratedRegex(@"^[A-Z]?\d{2,4}[A-Z]{1,2}$")]
    private static partial Regex DoorTagRx();

    [GeneratedRegex(@"^[A-Z]{1,4}-\d{1,4}[A-Z]?$")]
    private static partial Regex MarkRx();

    [GeneratedRegex(@"^\W*(?:HARDWARE|HDW|HW)\.?\s+SET\s*(?:NO\.?\s*)?(?:#\s*)?([A-Z]?\d{1,3}[A-Z]?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SetHeadingRx();

    [GeneratedRegex(@"^#?\d{1,3}[A-Z]?$")]
    private static partial Regex SetValueRx();

    public static bool IsDoorTag(string s) => DoorTagRx().IsMatch(s);
    public static bool IsMark(string s) => MarkRx().IsMatch(s);

    public static string Clean(string s) => s.Trim().Trim('(', ')', '[', ']', ',', '.', ';', ':', '*').ToUpperInvariant();

    private static bool Inside(RectPt r, RectPt b) =>
        b.X + b.W / 2 >= r.X && b.X + b.W / 2 <= r.X + r.W && b.Y + b.H / 2 >= r.Y && b.Y + b.H / 2 <= r.Y + r.H;

    /// <summary>The rows of the schedule in <paramref name="region"/> whose key words pass <paramref name="isKey"/>.</summary>
    public static ScheduleRowLayout Layout(IPdfDocument doc, int page, RectPt region, Func<string, bool> isKey)
    {
        var words = doc.Words(page).Where(w => w.Text.Trim().Length > 0 && Inside(region, w.Box)).ToList();
        var keys = words.Where(w => isKey(Clean(w.Text))).OrderBy(w => w.Box.X).ToList();
        if (keys.Count < 3) return new(region, [], 0, region.Y, "fewer than 3 keys in the schedule area");
        double h = words.Select(w => w.Box.H).Order().ElementAt(words.Count / 2);

        // key columns: left edges within a tolerance
        var columns = new List<List<PdfWord>>();
        foreach (var w in keys)
        {
            var c = columns.LastOrDefault();
            if (c is null || w.Box.X - c[0].Box.X > Math.Max(6, 1.5 * h)) columns.Add([w]); else c.Add(w);
        }
        var good = columns.Where(c => c.Count >= 3 && c.Select(w => Clean(w.Text)).Distinct().Count() >= 0.8 * c.Count).ToList();
        if (good.Count == 0) return new(region, [], 0, region.Y, "no column with one key per row (the tags repeat across rows)");
        int max = good.Max(c => c.Count);
        good = good.Where(c => c.Count >= 0.5 * max).ToList();

        var lines = FinishSheetFinder.Lines(words).OrderBy(l => l.Box.Y).ToList();
        var rows = new List<ScheduleRow>();
        var pitches = new List<double>();
        foreach (var col in good)
        {
            var ys = col.OrderBy(w => w.Box.Y).ToList();
            var deltas = ys.Zip(ys.Skip(1), (a, b) => b.Box.Y - a.Box.Y).Where(d => d > h * 0.5).Order().ToList();
            double pitch = deltas.Count > 0 ? deltas[deltas.Count / 2] : 2.5 * h;
            pitches.Add(pitch);
            for (int i = 0; i < ys.Count; i++)
            {
                var w = ys[i];
                double top = w.Box.Y - 0.45 * pitch;
                double nextY = i + 1 < ys.Count ? ys[i + 1].Box.Y : double.MaxValue;
                double bottom;
                if (nextY - w.Box.Y <= 2.5 * pitch) bottom = nextY - 0.45 * pitch;
                else
                {
                    // the last row of a group: down through its wrapped lines, stopping at a gap or the next key
                    double last = w.Box.Y + w.Box.H;
                    foreach (var l in lines.Where(l => l.Box.Y > w.Box.Y + 0.25 * w.Box.H && l.Box.Y < nextY - 0.45 * pitch))
                    {
                        if (l.Box.Y - last > 0.9 * pitch) break;
                        last = Math.Max(last, l.Box.Y + l.Box.H);
                    }
                    bottom = Math.Max(last + 0.2 * pitch, w.Box.Y + w.Box.H + 0.45 * pitch);
                }
                // a row after a group break carries the lines above it (a sub-heading such as "LEVEL 3")
                double prevBottom = i > 0 ? ys[i - 1].Box.Y + ys[i - 1].Box.H : region.Y;
                double lead = i > 0 && w.Box.Y - ys[i - 1].Box.Y > 2.5 * pitch
                    ? Math.Max(w.Box.Y - 8 * pitch, prevBottom)
                    : top;
                rows.Add(new ScheduleRow(Clean(w.Text), w.Box, top, bottom, Math.Min(lead, top)));
            }
        }
        double headerBottom = rows.Min(r => r.Top);
        return new(region, rows, pitches.Order().ElementAt(pitches.Count / 2), headerBottom, null);
    }

    /// <summary>
    /// The bands for the in-scope keys: the header plus each wanted row, merged and padded, each across the whole area.
    /// Keys not printed anywhere in the area are returned as not found (the scope check flags them); the whole area is
    /// returned when the rows can't be located reliably or the bands would cover most of it.
    /// </summary>
    public static ScopedAreas Bands(IPdfDocument doc, int page, RectPt region, Func<string, bool> isKey, IReadOnlyCollection<string> wanted)
    {
        var want = wanted.Select(Clean).Where(k => k.Length > 0).ToHashSet();
        if (want.Count == 0) return new([region], false, "no in-scope items for this schedule", []);
        var layout = Layout(doc, page, region, isKey);
        if (!layout.Ok) return new([region], false, layout.Problem!, []);
        var byKey = layout.Rows.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.ToList());
        var printed = doc.Words(page).Where(w => Inside(region, w.Box)).Select(w => Clean(w.Text)).ToHashSet();
        var notFound = new List<string>();
        var picked = new List<ScheduleRow>();
        foreach (var k in want.Order(KeyOrder.Instance))
        {
            if (byKey.TryGetValue(k, out var rs)) { picked.AddRange(rs); continue; }
            if (printed.Contains(k))
                return new([region], false, $"{k} is on the sheet but not in the schedule's key column", []);
            notFound.Add(k);
        }
        if (picked.Count == 0) return new([region], false, "none of the in-scope items is on this schedule", notFound);
        // every row is Edge's: the whole schedule goes as before (notes and legends below the rows included)
        if (layout.Rows.All(r => want.Contains(r.Key))) return new([region], false, "every row is in scope", notFound);

        double pad = 0.25 * layout.Pitch;
        var spans = new List<(double Top, double Bottom)> { (region.Y, layout.HeaderBottom) };
        spans.AddRange(picked.Select(r => (r.LeadTop - pad, r.Bottom + pad)));
        // a band never cuts a word: one it overlaps (a tag bubble, a taller note) is taken in whole
        var boxes = doc.Words(page).Where(w => w.Text.Trim().Length > 0 && Inside(region, w.Box)).Select(w => w.Box).ToList();
        var merged = MergeSpans(spans, layout.Pitch);
        for (int round = 0; round < 6; round++)
        {
            bool grew = false;
            for (int i = 0; i < merged.Count; i++)
            {
                var (top, bottom) = merged[i];
                foreach (var b in boxes.Where(b => b.Y < bottom && b.Y + b.H > top))
                {
                    if (b.Y < top) { top = b.Y - 0.5; grew = true; }
                    if (b.Y + b.H > bottom) { bottom = b.Y + b.H + 0.5; grew = true; }
                }
                merged[i] = (top, bottom);
            }
            if (!grew) break;
            merged = MergeSpans(merged, layout.Pitch);
        }
        var regions = merged
            .Select(s => (Top: Math.Max(region.Y, s.Top), Bottom: Math.Min(region.Y + region.H, s.Bottom)))
            .Where(s => s.Bottom - s.Top > 1)
            .Select(s => new RectPt(region.X, s.Top, region.W, s.Bottom - s.Top)).ToList();
        double share = regions.Sum(r => r.H) / Math.Max(1, region.H);
        if (share > MaxBandShare) return new([region], false, $"the in-scope rows are {share:P0} of the schedule", notFound);
        return new(regions, true, $"{picked.Count} of {layout.Rows.Count} rows plus the header, {share:P0} of the schedule height", notFound);
    }

    private static List<(double Top, double Bottom)> MergeSpans(IEnumerable<(double Top, double Bottom)> spans, double gap)
    {
        var merged = new List<(double Top, double Bottom)>();
        foreach (var s in spans.OrderBy(s => s.Top))
        {
            if (merged.Count > 0 && s.Top <= merged[^1].Bottom + gap)
                merged[^1] = (merged[^1].Top, Math.Max(merged[^1].Bottom, s.Bottom));
            else merged.Add(s);
        }
        return merged;
    }

    /// <summary>Door numbers on the schedule (the key column of the door schedule area).</summary>
    public static IReadOnlyList<ScheduleRow> DoorRows(IPdfDocument doc, int page, RectPt region)
    {
        var l = Layout(doc, page, region, IsDoorTag);
        return l.Ok ? l.Rows : [];
    }

    /// <summary>
    /// The hardware set of each door row, read off the vector text under the "HARDWARE SET" / "HW" column heading, or
    /// none when that column isn't found. Used to bring the sets of in-scope doors into scope.
    /// </summary>
    public static IReadOnlyDictionary<string, string> SetsOfDoors(IPdfDocument doc, int page, RectPt region)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var layout = Layout(doc, page, region, IsDoorTag);
        if (!layout.Ok) return result;
        var words = doc.Words(page).Where(w => Inside(region, w.Box)).ToList();
        var head = words.Where(w => w.Box.Y < layout.HeaderBottom && Regex.IsMatch(w.Text.Trim(), @"^(HARDWARE|HDW|HW)$", RegexOptions.IgnoreCase))
            .OrderByDescending(w => w.Box.Y).FirstOrDefault();
        if (head is null) return result;
        double cx = head.Box.X + head.Box.W / 2, tol = Math.Max(head.Box.W, 30);
        foreach (var r in layout.Rows)
        {
            var v = words.Where(w => Math.Abs(w.Box.Y - r.KeyBox.Y) < 0.4 * layout.Pitch && Math.Abs(w.Box.X + w.Box.W / 2 - cx) <= tol)
                .Select(w => Clean(w.Text)).FirstOrDefault(t => SetValueRx().IsMatch(t));
            if (v is not null) result.TryAdd(r.Key, ProjectScope.Normalize(ScopeKind.HardwareSet, v));
        }
        return result;
    }

    /// <summary>
    /// The hardware set boxes on a sheet: each "HARDWARE SET #n" heading with the lines in its column below it (to the
    /// next heading or a gap of 3 line heights), widened to the next box on the right (or the area edge) so no item
    /// column is cut.
    /// </summary>
    public static IReadOnlyList<SetBox> SetBoxes(IPdfDocument doc, int page, RectPt region)
    {
        var words = doc.Words(page).Where(w => w.Text.Trim().Length > 0 && Inside(region, w.Box)).ToList();
        var lines = FinishSheetFinder.Lines(words).ToList();
        var heads = lines.Where(l => SetHeadingRx().IsMatch(l.Text.Trim())).ToList();
        var boxes = new List<SetBox>();
        foreach (var hd in heads)
        {
            double lh = Math.Max(hd.Height, 6);
            double y = hd.Box.Y + hd.Box.H;
            var box = new List<FinishSheetFinder.TextLine> { hd };
            foreach (var l in lines.Where(l => Math.Abs(l.Box.X - hd.Box.X) < Math.Max(4, 0.5 * lh) && l.Box.Y > hd.Box.Y).OrderBy(l => l.Box.Y))
            {
                if (SetHeadingRx().IsMatch(l.Text.Trim()) || l.Box.Y - y > 3 * lh) break;
                box.Add(l);
                y = l.Box.Y + l.Box.H;
            }
            double top = hd.Box.Y - lh, bottom = y + lh;
            // right edge: the nearest heading to the right whose box rows overlap, else the area edge
            double right = heads.Where(o => o != hd && o.Box.X > hd.Box.X + 4 && o.Box.Y < bottom && o.Box.Y + 40 * lh > top)
                .Select(o => o.Box.X - lh).DefaultIfEmpty(region.X + region.W).Min();
            double left = Math.Max(region.X, hd.Box.X - 2 * lh);
            var number = ProjectScope.Normalize(ScopeKind.HardwareSet, SetHeadingRx().Match(hd.Text.Trim()).Groups[1].Value);
            boxes.Add(new SetBox(number, hd.Text, new RectPt(left, Math.Max(region.Y, top), Math.Max(1, right - left), Math.Min(region.Y + region.H, bottom) - Math.Max(region.Y, top))));
        }
        return boxes;
    }

    /// <summary>
    /// The boxes of the in-scope sets (the whole area when a set heading can't be found for every set that the sheet
    /// prints, or the boxes cover most of the area).
    /// </summary>
    public static ScopedAreas SetAreas(IPdfDocument doc, int page, RectPt region, IReadOnlyCollection<string> wanted)
    {
        var want = wanted.Select(w => ProjectScope.Normalize(ScopeKind.HardwareSet, w)).Where(w => w.Length > 0).ToHashSet();
        if (want.Count == 0) return new([region], false, "no in-scope hardware sets", []);
        var boxes = SetBoxes(doc, page, region);
        if (boxes.Count == 0) return new([region], false, "no hardware set headings in the vector text", []);
        var byNumber = boxes.GroupBy(b => b.Number).ToDictionary(g => g.Key, g => g.ToList());
        var notFound = want.Where(w => !byNumber.ContainsKey(w)).Order(KeyOrder.Instance).ToList();
        var picked = want.Where(byNumber.ContainsKey).SelectMany(w => byNumber[w]).ToList();
        if (picked.Count == 0) return new([region], false, "none of the in-scope sets is on this sheet", notFound);
        if (picked.Count == boxes.Count) return new([region], false, "every set box is in scope", notFound);
        double area = picked.Sum(b => b.Box.W * b.Box.H), full = Math.Max(1, region.W * region.H);
        if (area / full > MaxBandShare) return new([region], false, "the in-scope set boxes are most of the area", notFound);
        return new(picked.Select(b => b.Box).ToList(), true, $"{picked.Count} of {boxes.Count} set boxes", notFound);
    }
}
