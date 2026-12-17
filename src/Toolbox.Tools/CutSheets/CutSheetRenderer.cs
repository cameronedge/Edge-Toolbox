using System.Globalization;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using Toolbox.Documents;

namespace Toolbox.Tools.CutSheets;

public sealed record SheetBuildInfo(int Pages, int Highlights, bool AllVector, IReadOnlyList<string> Notes);

/// <summary>
/// Lays out submittal cut sheets with PDFsharp, matching the skill's Make-CutSheet.ps1 HTML/CSS on a Letter page:
/// header strip on every page (navy tag box, title, MFR / MODEL / FINISH, company logo, PROJECT, Page n of N,
/// navy rule), the source page underneath scaled to fit. Source pages are placed as vector forms (XPdfForm);
/// only rotated or odd-box pages fall back to a 200 dpi render. AI GEN pages: navy title band, sections,
/// TAG / CATEGORY / FINISH / GENERATED / PROJECT footer and the "AI GEN" badge, which is the only AI marking.
/// </summary>
public sealed class CutSheetRenderer
{
    // ---- geometry: CSS inches x 72 ----
    public const double PageW = 612, PageH = 792;
    private const double HdrL = 6, HdrR = 606, HdrTop = 2.88, HdrH = 25.92;
    private const double TagH = 22.32, TagMinW = 54, TagPad = 7.2;
    private const double LogoW = 100.8, LogoH = 22.32;
    public const double BodyL = 18, BodyR = 594, BodyTop = 36, BodyBottom = 783.36;

    private static readonly XColor Navy = XColor.FromArgb(0x1F, 0x30, 0x50);
    private static readonly XColor Gray = XColor.FromArgb(0x80, 0x80, 0x80);
    private static readonly XColor Ink = XColor.FromArgb(0x19, 0x19, 0x19);
    /// <summary>Light yellow, same as the skill: rgba(255,236,70,120/255).</summary>
    public static readonly XColor HighlightColor = XColor.FromArgb(120, 255, 236, 70);

    private const string Family = "Arial";
    private static readonly object FontGate = new();
    private static bool _fontsReady;

    /// <summary>PDFsharp's Core build needs a font source; use the installed Windows fonts unless a resolver is set.</summary>
    public static void EnsureFonts()
    {
        if (_fontsReady) return;
        lock (FontGate)
        {
            if (_fontsReady) return;
            if (GlobalFontSettings.FontResolver is null)
            {
                try { GlobalFontSettings.UseWindowsFontsUnderWindows = true; }
                catch (InvalidOperationException) { /* already chosen by another component */ }
            }
            _fontsReady = true;
        }
    }

    private readonly IPdfService _pdf;
    private readonly IOcrService? _ocr;

    public CutSheetRenderer(IPdfService pdf, IOcrService? ocr)
    {
        _pdf = pdf;
        _ocr = ocr;
        EnsureFonts();
    }

    // ======================= manufacturer sheet =======================

    /// <param name="keptPages">1-based pages of the source to keep, in order.</param>
    /// <param name="multiItem">The source shows several products (series sheet / size table): highlight even on one page.</param>
    public async Task<SheetBuildInfo> BuildManufacturerAsync(string sourcePdf, IReadOnlyList<int> keptPages, SheetHeader header,
        HighlightSpec highlight, bool multiItem, string? logoFile, string destTemp, CancellationToken ct = default)
    {
        if (keptPages.Count == 0) throw new ArgumentException("No pages to keep.", nameof(keptPages));
        var notes = new List<string>();
        using var src = _pdf.Open(sourcePdf);
        foreach (var p in keptPages)
            if (p < 1 || p > src.PageCount) throw new ArgumentOutOfRangeException(nameof(keptPages), $"Page {p} is outside 1..{src.PageCount}.");

        // ---- highlight plan: exactly one for terms (the most prominent place), plus any explicit boxes ----
        var terms = highlight.None ? [] :
            highlight.Terms.Count > 0 ? highlight.Terms :
            highlight.IsAuto && (keptPages.Count > 1 || multiItem) ? HighlightSpec.ModelTerms(header.Model) : (IReadOnlyList<string>)[];
        TermHit? best = null;
        if (terms.Count > 0)
        {
            var hits = new List<TermHit>();
            for (int k = 0; k < keptPages.Count; k++)
            {
                var words = await WordsAsync(src, keptPages[k] - 1, terms, ct).ConfigureAwait(false);
                hits.AddRange(TermFinder.Find(words, terms).Select(h => new TermHit(h.Term, k, h.Box)));
            }
            best = TermFinder.MostProminent(hits);
            if (best is null) notes.Add($"model not found for highlight ({string.Join(", ", terms)}); give a pN:x,y,w,h box");
        }

        using var doc = NewDocument(header);
        int n = keptPages.Count, highlights = 0;
        bool allVector = true;
        XPdfForm? form = null;
        try
        {
            try { form = XPdfForm.FromFile(sourcePdf); }
            catch (Exception e) { notes.Add("vector import failed, pages rendered: " + e.Message); }

            for (int k = 0; k < n; k++)
            {
                ct.ThrowIfCancellationRequested();
                int pi = keptPages[k] - 1;
                var (pw, ph) = src.PageSize(pi);
                double s = Math.Min((BodyR - BodyL) / pw, (BodyBottom - BodyTop) / ph);
                double dw = pw * s, dh = ph * s, dx = BodyL + (BodyR - BodyL - dw) / 2, dy = BodyTop;

                var page = doc.AddPage();
                page.Width = XUnit.FromPoint(PageW);
                page.Height = XUnit.FromPoint(PageH);
                using (var g = XGraphics.FromPdfPage(page))
                {
                    bool placed = false;
                    if (form is not null && CanPlaceVector(form, pi, pw, ph))
                    {
                        form.PageNumber = pi + 1;
                        g.DrawImage(form, dx, dy, dw, dh);
                        placed = true;
                    }
                    if (!placed)
                    {
                        allVector = false;
                        int px = (int)Math.Clamp(Math.Round(pw * 200 / 72.0), 300, 5000);
                        var png = await src.RenderPngAsync(pi, px, null, ct).ConfigureAwait(false);
                        using var ms = new MemoryStream(png);
                        using var img = XImage.FromStream(ms);
                        g.DrawImage(img, dx, dy, dw, dh);
                    }

                    var brush = new XSolidBrush(HighlightColor);
                    if (best is not null && best.KeptIndex == k)
                    {
                        var b = best.Box;
                        double pad = Math.Max(1.08, b.H * 0.25); // the skill pads 25% of the text height (min 3 px at 200 dpi)
                        g.DrawRectangle(brush, dx + (b.X - pad) * s, dy + (b.Y - pad) * s, (b.W + 2 * pad) * s, (b.H + 2 * pad) * s);
                        highlights++;
                    }
                    foreach (var bx in highlight.None ? [] : highlight.Boxes.Where(b => b.Page == k + 1))
                    {
                        g.DrawRectangle(brush, dx + bx.X * dw, dy + bx.Y * dh, bx.W * dw, bx.H * dh);
                        highlights++;
                    }
                    DrawHeader(g, header, k + 1, n, logoFile);
                }
            }
        }
        finally { form?.Dispose(); }

        doc.Save(destTemp);
        return new SheetBuildInfo(n, highlights, allVector, notes);
    }

    /// <summary>Words of a page: PDF text, then OCR when the text has no hit (or there is no text).</summary>
    private async Task<IReadOnlyList<PdfWord>> WordsAsync(IPdfDocument src, int pi, IReadOnlyList<string> terms, CancellationToken ct)
    {
        var words = src.Words(pi);
        if (TermFinder.Find(words, terms).Any() || _ocr is null) return words;
        try { return await CutSheetDownloader.OcrPageAsync(src, pi, _ocr, ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException) { return words; }
    }

    private static bool CanPlaceVector(XPdfForm form, int pageIndex, double pw, double ph)
    {
        try
        {
            if (pageIndex >= form.PageCount) return false;
            form.PageNumber = pageIndex + 1;
            var p = form.Page;
            int rot = p is null ? 0 : ((p.Elements.GetInteger("/Rotate") % 360) + 360) % 360;
            if (rot != 0) return false;
            // the form must show the same area PdfPig measured (CropBox); else the highlight would drift
            return Math.Abs(form.PointWidth - pw) < 1.5 && Math.Abs(form.PointHeight - ph) < 1.5;
        }
        catch (Exception) { return false; }
    }

    // ======================= AI GEN sheet =======================

    public SheetBuildInfo BuildAi(AiSpec spec, SheetHeader header, string? logoFile, DateTime generated, string destTemp)
    {
        using var doc = NewDocument(header);
        var page = doc.AddPage();
        page.Width = XUnit.FromPoint(PageW);
        page.Height = XUnit.FromPoint(PageH);
        using (var g = XGraphics.FromPdfPage(page))
        {
            DrawAiBody(g, spec, header, generated);
            DrawHeader(g, header, 1, 1, logoFile);
        }
        doc.Save(destTemp);
        return new SheetBuildInfo(1, 0, true, []);
    }

    private static void DrawAiBody(XGraphics g, AiSpec spec, SheetHeader h, DateTime generated)
    {
        const double cardL = BodyL + 32.4, cardR = BodyR - 32.4, cardTop = BodyTop + 8.64, cardBottom = BodyBottom - 18;
        double cardW = cardR - cardL;

        // ---- band ----
        var eyebrow = Font(7.5, true);
        var ttl = Font(15.75, true);
        var mf = Font(9, false);
        double padX = 14.4, y = cardTop + 10.08;
        var titleLines = Wrap(g, spec.Title.Length > 0 ? spec.Title : h.Title, ttl, cardW - 2 * padX);
        var mfrText = (spec.Manufacturer.Length > 0 ? spec.Manufacturer : h.Mfr).ToUpperInvariant();
        var mfLines = Wrap(g, mfrText, mf, cardW - 2 * padX);
        double bandH = 10.08 + 9 + 3 + titleLines.Count * 18 + 3 + mfLines.Count * 10.5 + 10.08;
        g.DrawRectangle(new XSolidBrush(Navy), cardL, cardTop, cardW, bandH);
        Text(g, "PRODUCT SPECIFICATION SUMMARY", eyebrow, XColor.FromArgb(0xAE, 0xC3, 0xE6), cardL + padX, y);
        y += 9 + 3;
        foreach (var l in titleLines) { Text(g, l, ttl, XColors.White, cardL + padX, y); y += 18; }
        y += 3;
        foreach (var l in mfLines) { Text(g, l, mf, XColors.White, cardL + padX, y); y += 10.5; }
        y = cardTop + bandH;

        // ---- footer (bottom of the card) ----
        double footH = 3.6 + 7 + 6.2 + 11 + 5.04;
        double footTop = cardBottom - footH;
        var navyPen = new XPen(Navy, 1.125);
        g.DrawLine(navyPen, cardL, footTop, cardR, footTop);
        string[] labels = ["TAG", "CATEGORY", "FINISH", "GENERATED", "PROJECT"];
        string[] values =
        [
            h.Tag, CutSheetCategories.Normalize(h.Category), h.Finish,
            generated.ToString("M/d/yyyy", CultureInfo.InvariantCulture), h.Project.ToUpperInvariant(),
        ];
        double cw = cardW / 5;
        var lab = Font(6, true);
        var val = Font(9, true);
        for (int i = 0; i < 5; i++)
        {
            double cx = cardL + i * cw;
            if (i > 0) g.DrawLine(new XPen(Navy, 0.75), cx, footTop, cx, cardBottom);
            Text(g, labels[i], lab, XColor.FromArgb(0x66, 0x66, 0x66), cx + 5.76, footTop + 3.6);
            var v = Fit(g, values[i], val, cw - 11.5);
            Text(g, v, val, Ink, cx + 5.76, footTop + 3.6 + 7 + 6.2);
        }

        // ---- sections (clipped above the footer, like overflow:hidden) ----
        var body = Font(7.95, false);
        var bodyB = Font(7.95, true);
        var h3 = Font(8.25, true);
        double lh = 7.95 * 1.38, x0 = cardL + 14.4, w0 = cardW - 28.8;
        var state = g.Save();
        g.IntersectClip(new XRect(cardL, y, cardW, footTop - y));
        y += 1.44;

        void Heading(string t)
        {
            y += 8.64;
            Text(g, t, h3, Navy, x0, y);
            y += 10;
            g.DrawLine(new XPen(Navy, 0.75), x0, y, x0 + w0, y);
            y += 3.6 + 0.75;
        }
        void Para(string t)
        {
            foreach (var l in Wrap(g, t.Length > 0 ? t : "-", body, w0)) { Text(g, l, body, Ink, x0, y + 1.2); y += lh; }
        }
        void Bullets(IReadOnlyList<string> items, XFont f, XColor c)
        {
            if (items.Count == 0) { Para("-"); return; }
            foreach (var it in items)
            {
                var lines = Wrap(g, it, f, w0 - 18);
                Text(g, "•", f, c, x0 + 7, y + 1.2);
                foreach (var l in lines) { Text(g, l, f, c, x0 + 18, y + 1.2); y += lh * (f.Size / body.Size); }
            }
        }

        Heading("DESCRIPTION");
        Para(spec.Description);
        Heading("SPECIFICATIONS");
        var gridPen = new XPen(XColor.FromArgb(0xDD, 0xDD, 0xDD), 0.75);
        foreach (var row in spec.Specifications)
        {
            var k = row.Count > 0 ? row[0] : "";
            var v = row.Count > 1 ? row[1] : "";
            var kl = Wrap(g, k, bodyB, w0 * 0.3 - 4);
            var vl = Wrap(g, v, body, w0 * 0.7);
            int lines = Math.Max(1, Math.Max(kl.Count, vl.Count));
            for (int i = 0; i < kl.Count; i++) Text(g, kl[i], bodyB, Ink, x0, y + 1.2 + 0.75 + i * lh);
            for (int i = 0; i < vl.Count; i++) Text(g, vl[i], body, Ink, x0 + w0 * 0.3, y + 1.2 + 0.75 + i * lh);
            y += lines * lh + 1.5;
            g.DrawLine(gridPen, x0, y, x0 + w0, y);
        }
        Heading("FEATURES");
        Bullets(spec.Features, body, Ink);
        Heading("STANDARDS & CERTIFICATIONS");
        Bullets(spec.Standards, body, Ink);
        Heading("AVAILABLE FINISHES");
        Para(spec.Finishes);
        if (spec.Sources.Count > 0)
        {
            Heading("SOURCES");
            Bullets(spec.Sources, Font(6.75, false), Navy);
        }
        g.Restore(state);

        // ---- card border + badge ----
        g.DrawRectangle(navyPen, cardL, cardTop, cardW, cardBottom - cardTop);
        var badge = Font(6.375, true);
        double bw = g.MeasureString("AI GEN", badge).Width + 9, bh = 6.375 * 1.15 + 3;
        double bx = cardR - bw, by = BodyBottom - bh;
        g.DrawRectangle(new XSolidBrush(XColor.FromArgb(0x44, 0x44, 0x44)), bx, by, bw, bh);
        Text(g, "AI GEN", badge, XColor.FromArgb(0xF0, 0xB0, 0x30), bx + 4.5, by + 1.5);
    }

    // ======================= header strip =======================

    public static void DrawHeader(XGraphics g, SheetHeader h, int pageNo, int pageCount, string? logoFile)
    {
        // white backing so a source page that reaches the top never shows through the header
        g.DrawRectangle(XBrushes.White, 0, 0, PageW, HdrTop + HdrH);

        var tagFont = Font(12.75, true);
        double tagW = Math.Max(TagMinW, g.MeasureString(h.Tag, tagFont).Width + 2 * TagPad);
        g.DrawRectangle(new XSolidBrush(Navy), HdrL, HdrTop, tagW, TagH);
        g.DrawString(h.Tag, tagFont, XBrushes.White, new XRect(HdrL, HdrTop, tagW, TagH), XStringFormats.Center);

        // right block: PROJECT / Page n of N
        var small = Font(7.2, false);
        var smallB = Font(7.2, true);
        var project = h.Project.ToUpperInvariant();
        var pageText = $"Page {pageNo} of {pageCount}";
        double rtW = Math.Max(g.MeasureString(project, small).Width, g.MeasureString(pageText, smallB).Width);
        double rtL = HdrR - rtW;
        TextRight(g, project, small, Gray, HdrR, HdrTop + 1.5);
        TextRight(g, pageText, smallB, Ink, HdrR, HdrTop + 1.5 + 8.64 + 1.5);

        // logo slot (blank when there is no logo file)
        double logoR = rtL - 7.2, logoL = logoR - LogoW;
        if (logoFile is not null && File.Exists(logoFile))
        {
            try
            {
                using var img = XImage.FromFile(logoFile);
                double iw = img.PointWidth, ih = img.PointHeight;
                if (iw > 0 && ih > 0)
                {
                    double sc = Math.Min(LogoW / iw, LogoH / ih);
                    double w = iw * sc, hh = ih * sc;
                    g.DrawImage(img, logoR - w, HdrTop + (LogoH - hh) / 2, w, hh);
                }
            }
            catch (Exception) { /* unreadable logo: leave the slot blank */ }
        }

        // middle: title + MFR / MODEL / FINISH
        double midL = HdrL + tagW + 7.92, midW = logoL - 7.2 - midL;
        var titleFont = Font(8.625, true);
        Text(g, Fit(g, h.Title.ToUpperInvariant(), titleFont, midW), titleFont, Ink, midL, HdrTop + 0.75 + 0.6);
        var sub = new List<string>();
        if (h.Mfr.Length > 0) sub.Add("MFR: " + h.Mfr);
        if (h.Model.Length > 0) sub.Add("MODEL: " + h.Model);
        if (h.Finish.Length > 0) sub.Add("FINISH: " + h.Finish);
        Text(g, Fit(g, string.Join("    ", sub).ToUpperInvariant(), small, midW), small, Gray, midL, HdrTop + 0.75 + 10.6 + 1.5);

        g.DrawLine(new XPen(Navy, 0.825), HdrL, HdrTop + HdrH, HdrR, HdrTop + HdrH);
    }

    // ======================= helpers =======================

    private static PdfDocument NewDocument(SheetHeader h)
    {
        var d = new PdfDocument();
        d.Info.Creator = "Toolbox";
        d.Info.Title = $"{h.Tag} {h.Title}".Trim();
        d.Options.CompressContentStreams = true;
        return d;
    }

    private static XFont Font(double size, bool bold) => new(Family, size, bold ? XFontStyleEx.Bold : XFontStyleEx.Regular);

    private static void Text(XGraphics g, string s, XFont f, XColor c, double x, double top) =>
        g.DrawString(s, f, new XSolidBrush(c), x, top, XStringFormats.TopLeft);

    private static void TextRight(XGraphics g, string s, XFont f, XColor c, double right, double top) =>
        g.DrawString(s, f, new XSolidBrush(c), right - g.MeasureString(s, f).Width, top, XStringFormats.TopLeft);

    /// <summary>Cuts text to the width with an ellipsis (CSS text-overflow: ellipsis).</summary>
    public static string Fit(XGraphics g, string s, XFont f, double width)
    {
        if (width <= 0) return "";
        if (g.MeasureString(s, f).Width <= width) return s;
        int n = s.Length;
        while (n > 0 && g.MeasureString(s[..n].TrimEnd() + "…", f).Width > width) n--;
        return n == 0 ? "" : s[..n].TrimEnd() + "…";
    }

    public static List<string> Wrap(XGraphics g, string text, XFont f, double width)
    {
        var lines = new List<string>();
        foreach (var para in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            var cur = "";
            foreach (var w0 in para.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var w = w0;
                while (g.MeasureString(w, f).Width > width && w.Length > 1)
                {
                    if (cur.Length > 0) { lines.Add(cur); cur = ""; }
                    int n = w.Length - 1;
                    while (n > 1 && g.MeasureString(w[..n], f).Width > width) n--;
                    lines.Add(w[..n]);
                    w = w[n..];
                }
                var trial = cur.Length == 0 ? w : cur + " " + w;
                if (cur.Length == 0 || g.MeasureString(trial, f).Width <= width) cur = trial;
                else { lines.Add(cur); cur = w; }
            }
            if (cur.Length > 0 || lines.Count == 0) lines.Add(cur);
        }
        return lines;
    }
}
