using Toolbox.Documents.Pdf;
using Toolbox.Tools.Narrative;

namespace Toolbox.Tools.WoPackages;

/// <summary>What the cover page shows. No pricing field exists on purpose.</summary>
public sealed record WoCoverData(
    string ProjectName,
    DateTime Date,
    string ArchSetName,
    WoPlan Plan);

/// <summary>
/// The scope cover page(s) of a WO package, letter portrait: WO header, the narrative lines
/// (description, area, scope code, U/M, quantity, furnished/installed), the sheets in the package with their
/// page numbers, and an unresolved-references box. Flows onto more cover pages when the scope is long.
/// </summary>
public static class WoCoverPage
{
    private const double W = PdfComposer.LetterWidth, H = PdfComposer.LetterHeight;
    private const double M = 40, Right = W - M, Bottom = H - 48, Inner = W - 2 * M;
    private const string Navy = "#1F3A5F", Grey = "#5A6472", Rule = "#B8C0CC", Head = "#E4E9F0", Zebra = "#F6F8FA", Red = "#B03A2E";

    /// <summary>Lays out the cover; returns the composer (not yet saved) with its pages.</summary>
    public static PdfComposer Compose(WoCoverData data)
    {
        // Sheet page numbers depend on how many cover pages there are: lay out, then again if it overflowed.
        var c = Layout(data, coverPages: 1);
        if (c.PageCount != 1) c = Layout(data, c.PageCount);
        return c;
    }

    public static int Save(WoCoverData data, string path)
    {
        var c = Compose(data);
        c.Save(path, $"{data.Plan.DwgNo} - {data.Plan.Description}");
        return c.PageCount;
    }

    private sealed class Cursor(PdfComposer c, WoCoverData d)
    {
        public double Y;
        public int Page;
        public Action? RepeatHeader;

        public void NewPage(bool first = false)
        {
            c.AddPage(W, H);
            Page++;
            if (first) { Y = FirstHeader(c, d); return; }
            c.Rect(M, 30, Inner, 22, fillHex: Navy);
            c.Text(M + 8, 36, PdfComposer.Fit($"{d.Plan.DwgNo}   {d.Plan.Description}   (continued)", 11, Inner - 16, bold: true), 11, bold: true, colorHex: "#FFFFFF");
            Y = 66;
            RepeatHeader?.Invoke();
        }

        public void Ensure(double h)
        {
            if (Y + h > Bottom) NewPage();
        }
    }

    private static PdfComposer Layout(WoCoverData d, int coverPages)
    {
        var c = new PdfComposer();
        var cur = new Cursor(c, d);
        cur.NewPage(first: true);

        Scope(c, cur, d);
        Sheets(c, cur, d, coverPages);
        Unresolved(c, cur, d);

        int n = c.PageCount;
        // Footers are drawn last so they can say "x of n" (the composer appends to each page's ops in order,
        // so re-open each page by index).
        Footers(c, d, n);
        return c;
    }

    private static double FirstHeader(PdfComposer c, WoCoverData d)
    {
        var p = d.Plan;
        c.Rect(M, 32, Inner, 70, fillHex: Navy);
        c.Text(M + 12, 40, "WORK ORDER PACKAGE", 8, bold: true, colorHex: "#C9D6E8");
        c.Text(M + 12, 54, PdfComposer.Fit(p.DwgNo, 24, 150, bold: true), 24, bold: true, colorHex: "#FFFFFF");
        double descX = M + 12 + Math.Max(70, PdfComposer.Measure(p.DwgNo, 24, true) + 16);
        double descW = Right - 190 - descX;
        var descLines = PdfComposer.Wrap(p.Description, 14, descW, bold: true).Take(2).ToList();
        double dy = descLines.Count == 1 ? 60 : 52;
        foreach (var l in descLines) { c.Text(descX, dy, l, 14, bold: true, colorHex: "#FFFFFF"); dy += 16; }

        c.TextRight(Right - 12, 42, PdfComposer.Fit(d.ProjectName, 10, 170, bold: true), 10, bold: true, colorHex: "#FFFFFF");
        c.TextRight(Right - 12, 58, d.Date.ToString("MMMM d, yyyy"), 9, colorHex: "#C9D6E8");
        c.TextRight(Right - 12, 72, "Scope + arch pages", 8, colorHex: "#C9D6E8");

        double y = 112;
        var info = new List<string>();
        if (p.WorkOrder?.Region is { Length: > 0 } region) info.Add($"Region: {region}");
        if (p.WorkOrder?.Sections is { Count: > 0 } secs) info.Add($"Sections: {string.Join(", ", secs)}");
        info.Add($"Arch set: {d.ArchSetName}");
        foreach (var l in PdfComposer.Wrap(string.Join("  |  ", info), 8.5, Inner))
        {
            c.Text(M, y, l, 8.5, colorHex: Grey);
            y += 11;
        }
        return y + 8;
    }

    private static void Heading(PdfComposer c, Cursor cur, string text)
    {
        cur.Ensure(40);
        c.Text(M, cur.Y, text, 10.5, bold: true, colorHex: Navy);
        c.Line(M, cur.Y + 15, Right, cur.Y + 15, 1, Navy);
        cur.Y += 21;
    }

    // ---------------- Scope table ----------------

    private static readonly (string Title, double Width)[] ScopeCols =
        [("Description", 196), ("Area", 52), ("Scope code", 118), ("U/M", 34), ("Qty", 46), ("Furn. / Inst.", 86)];

    private static void Scope(PdfComposer c, Cursor cur, WoCoverData d)
    {
        var lines = d.Plan.WorkOrder?.Lines ?? [];
        Heading(c, cur, $"SCOPE  ({lines.Count} narrative line{(lines.Count == 1 ? "" : "s")})");
        if (lines.Count == 0)
        {
            var msg = d.Plan.FromBuilderOnly
                ? "No narrative lines for this work order. It was built from the Drafting WO Builder description alone."
                : "No narrative lines for this work order.";
            foreach (var l in PdfComposer.Wrap(msg, 9, Inner)) { c.Text(M, cur.Y, l, 9, colorHex: Grey); cur.Y += 12; }
            cur.Y += 10;
            return;
        }

        void Header()
        {
            double x = M;
            c.Rect(M, cur.Y, Inner, 16, fillHex: Head);
            foreach (var (t, w) in ScopeCols)
            {
                if (t is "Qty") c.TextRight(x + w - 4, cur.Y + 4, t, 8, bold: true);
                else c.Text(x + 4, cur.Y + 4, t, 8, bold: true);
                x += w;
            }
            cur.Y += 16;
        }

        cur.Ensure(16 + 20);
        Header();
        cur.RepeatHeader = Header;
        string? section = null;
        int i = 0;
        foreach (var line in lines)
        {
            if (line.Section is { Length: > 0 } s && s != section && s != d.Plan.Description)
            {
                cur.Ensure(16 + 16);
                c.Rect(M, cur.Y, Inner, 15, fillHex: "#EEF2F7");
                c.Text(M + 4, cur.Y + 3.5, PdfComposer.Fit(s, 8.5, Inner - 8, bold: true), 8.5, bold: true, colorHex: Navy);
                cur.Y += 15;
            }
            section = line.Section;
            Row(c, cur, line, i++ % 2 == 1);
        }
        cur.RepeatHeader = null;
        c.Line(M, cur.Y, Right, cur.Y, 0.5, Rule);
        cur.Y += 16;
    }

    private static void Row(PdfComposer c, Cursor cur, NarrativeLine l, bool zebra)
    {
        const double fs = 8, lh = 10;
        string fi = FurnInst(l.Furnished, l.Installed);
        var cells = new[]
        {
            PdfComposer.Wrap(l.Description, fs, ScopeCols[0].Width - 8),
            PdfComposer.Wrap(l.Area, fs, ScopeCols[1].Width - 8),
            PdfComposer.Wrap(l.ScopeCode, fs, ScopeCols[2].Width - 8),
            PdfComposer.Wrap(l.UnitOfMeasure, fs, ScopeCols[3].Width - 8),
            (IReadOnlyList<string>)[PdfComposer.Fit(Qty(l), fs, ScopeCols[4].Width - 8)],
            PdfComposer.Wrap(fi, fs, ScopeCols[5].Width - 8),
        };
        int n = Math.Max(1, cells.Max(x => x.Count));
        double h = n * lh + 6;
        cur.Ensure(h);
        if (zebra) c.Rect(M, cur.Y, Inner, h, fillHex: Zebra);
        double x = M;
        for (int k = 0; k < cells.Length; k++)
        {
            double w = ScopeCols[k].Width;
            for (int j = 0; j < cells[k].Count; j++)
            {
                if (k == 4) c.TextRight(x + w - 4, cur.Y + 3 + j * lh, cells[k][j], fs, bold: true);
                else c.Text(x + 4, cur.Y + 3 + j * lh, cells[k][j], fs);
            }
            x += w;
        }
        c.Line(M, cur.Y + h, Right, cur.Y + h, 0.25, Rule);
        cur.Y += h;
    }

    /// <summary>Quantity as written in the narrative (col N), trimmed of trailing zeros.</summary>
    public static string Qty(NarrativeLine l) =>
        l.Quantity is decimal q ? q.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : l.QuantityText;

    public static string FurnInst(string f, string i)
    {
        f = (f ?? "").Trim(); i = (i ?? "").Trim();
        if (f.Length == 0 && i.Length == 0) return "";
        if (string.Equals(f, i, StringComparison.OrdinalIgnoreCase)) return f;
        return $"{(f.Length > 0 ? f : "-")} / {(i.Length > 0 ? i : "-")}";
    }

    // ---------------- Sheets ----------------

    private static readonly (string Title, double Width)[] SheetCols =
        [("Pkg page", 56), ("Sheet", 62), ("Set page", 56), ("Referenced details", 200), ("Note", 158)];

    private static void Sheets(PdfComposer c, Cursor cur, WoCoverData d, int coverPages)
    {
        var sheets = d.Plan.Sheets;
        Heading(c, cur, $"DRAWINGS IN THIS PACKAGE  ({sheets.Count} sheet{(sheets.Count == 1 ? "" : "s")}, pages {coverPages + 1}-{coverPages + sheets.Count})");
        if (sheets.Count == 0)
        {
            c.Text(M, cur.Y, "No arch pages were found for this work order.", 9, colorHex: Red);
            cur.Y += 22;
            return;
        }
        void Header()
        {
            double x = M;
            c.Rect(M, cur.Y, Inner, 16, fillHex: Head);
            foreach (var (t, w) in SheetCols) { c.Text(x + 4, cur.Y + 4, t, 8, bold: true); x += w; }
            cur.Y += 16;
        }
        cur.Ensure(16 + 14);
        Header();
        cur.RepeatHeader = Header;
        for (int i = 0; i < sheets.Count; i++)
        {
            var s = sheets[i];
            var det = s.Details.Count == 0 ? "whole sheet" : string.Join(", ", s.Details);
            var detLines = PdfComposer.Wrap(det, 8, SheetCols[3].Width - 8);
            var noteLines = PdfComposer.Wrap(s.Note ?? "", 7.5, SheetCols[4].Width - 8);
            double h = Math.Max(detLines.Count, noteLines.Count) * 10 + 5;
            cur.Ensure(h);
            if (i % 2 == 1) c.Rect(M, cur.Y, Inner, h, fillHex: Zebra);
            double x = M, y = cur.Y + 3;
            c.Text(x + 4, y, (coverPages + i + 1).ToString(), 8.5, bold: true); x += SheetCols[0].Width;
            c.Text(x + 4, y, s.Sheet, 8.5, bold: true, colorHex: Navy); x += SheetCols[1].Width;
            c.Text(x + 4, y, (s.SourcePage + 1).ToString(), 8, colorHex: Grey); x += SheetCols[2].Width;
            for (int j = 0; j < detLines.Count; j++) c.Text(x + 4, y + j * 10, detLines[j], 8);
            x += SheetCols[3].Width;
            for (int j = 0; j < noteLines.Count; j++) c.Text(x + 4, y + j * 10, noteLines[j], 7.5, colorHex: Grey);
            c.Line(M, cur.Y + h, Right, cur.Y + h, 0.25, Rule);
            cur.Y += h;
        }
        cur.RepeatHeader = null;
        cur.Y += 16;
    }

    // ---------------- Unresolved ----------------

    private static void Unresolved(PdfComposer c, Cursor cur, WoCoverData d)
    {
        var items = d.Plan.Unresolved;
        var lines = items.Count == 0
            ? new List<string> { "None. Every reference resolved to a sheet in the arch set." }
            : items.SelectMany(u => PdfComposer.Wrap("- " + u, 8.5, Inner - 24)).ToList();
        const double lh = 11.5;
        int start = 0;
        bool first = true;
        while (start < lines.Count || first)
        {
            cur.Ensure(26 + lh * Math.Min(3, Math.Max(1, lines.Count - start)) + 10);
            int fit = Math.Max(1, (int)((Bottom - cur.Y - 26 - 10) / lh));
            int take = Math.Min(fit, lines.Count - start);
            double h = 26 + take * lh + 8;
            string col = items.Count == 0 ? "#2E7D4F" : Red;
            c.Rect(M, cur.Y, Inner, h, fillHex: items.Count == 0 ? "#F1F8F4" : "#FCF1F0", strokeHex: col, width: 1.25);
            c.Text(M + 10, cur.Y + 8, first ? $"UNRESOLVED REFERENCES  ({items.Count})" : "UNRESOLVED REFERENCES (continued)", 10, bold: true, colorHex: col);
            for (int j = 0; j < take; j++) c.Text(M + 12, cur.Y + 26 + j * lh, lines[start + j], 8.5);
            cur.Y += h + 10;
            start += take;
            first = false;
            if (start < lines.Count) cur.NewPage();
        }
    }

    private static void Footers(PdfComposer c, WoCoverData d, int n)
    {
        for (int i = 0; i < n; i++)
        {
            c.SelectPage(i);
            c.Line(M, H - 38, Right, H - 38, 0.5, Rule);
            c.Text(M, H - 32, PdfComposer.Fit($"{d.ProjectName}  |  {d.Plan.DwgNo} - {d.Plan.Description}  |  Toolbox WO Package Builder. Quantities from the narrative; no pricing.", 7, Inner - 90), 7, colorHex: Grey);
            c.TextRight(Right, H - 32, $"Cover {i + 1} of {n}", 7, bold: true, colorHex: Grey);
        }
    }
}
