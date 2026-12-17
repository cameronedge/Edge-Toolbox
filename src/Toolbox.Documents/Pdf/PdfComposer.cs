using System.Text;
using PdfSharp.Pdf;
using static Toolbox.Documents.Pdf.PdfWriteHelpers;

namespace Toolbox.Documents.Pdf;

/// <summary>
/// Draws simple print pages (text, lines, boxes) with the base-14 Helvetica fonts, so no font files or
/// font resolver are needed. Coordinates are points from the TOP-LEFT of the page, as everywhere in the API.
/// Text positions are the top of the text line (the baseline is placed at y + ascent).
/// </summary>
public sealed class PdfComposer
{
    private sealed record PageOps(double Width, double Height, StringBuilder Ops);

    private readonly List<PageOps> _pages = [];
    private int _current = -1;
    private PageOps Current => _current >= 0 ? _pages[_current] : throw new InvalidOperationException("Call AddPage first.");

    public const double LetterWidth = 612, LetterHeight = 792, TabloidWidth = 792, TabloidHeight = 1224;
    public static double Ascent => Helvetica.Ascent;

    public int PageCount => _pages.Count;
    public (double Width, double Height) PageSize => (Current.Width, Current.Height);

    /// <summary>Adds a page and makes it the one drawn on.</summary>
    public void AddPage(double width = LetterWidth, double height = LetterHeight)
    {
        _pages.Add(new PageOps(width, height, new StringBuilder()));
        _current = _pages.Count - 1;
    }

    /// <summary>Draws on an earlier page (0-based), e.g. to add "page x of n" footers at the end.</summary>
    public void SelectPage(int index)
    {
        if (index < 0 || index >= _pages.Count) throw new ArgumentOutOfRangeException(nameof(index));
        _current = index;
    }

    /// <summary>Helvetica width of the text. Bold is estimated (Helvetica-Bold is about 7% wider).</summary>
    public static double Measure(string text, double size, bool bold = false) => Helvetica.Width(text ?? "", size) * (bold ? 1.07 : 1.0);

    /// <summary>Greedy word wrap to the width (explicit newlines kept).</summary>
    public static IReadOnlyList<string> Wrap(string text, double size, double maxWidth, bool bold = false) =>
        Helvetica.Wrap(text ?? "", size, bold ? maxWidth / 1.07 : maxWidth);

    /// <summary>Cuts the text to the width, ending in "...".</summary>
    public static string Fit(string text, double size, double maxWidth, bool bold = false)
    {
        text ??= "";
        if (Measure(text, size, bold) <= maxWidth) return text;
        for (int n = text.Length - 1; n > 0; n--)
        {
            var t = text[..n].TrimEnd() + "...";
            if (Measure(t, size, bold) <= maxWidth) return t;
        }
        return "";
    }

    private double Y(double top) => Current.Height - top;

    public void Text(double x, double top, string text, double size, bool bold = false, string colorHex = "#000000")
    {
        if (string.IsNullOrEmpty(text)) return;
        var col = ParseColor(colorHex, (0, 0, 0));
        double baseline = Y(top + Helvetica.Ascent * size);
        Current.Ops.Append($"BT {Rgb(col)} rg /{(bold ? "HelvB" : "Helv")} {F(size)} Tf 1 0 0 1 {F(x)} {F(baseline)} Tm {ContentString(text)} Tj ET\n");
    }

    public void TextRight(double right, double top, string text, double size, bool bold = false, string colorHex = "#000000") =>
        Text(right - Measure(text, size, bold), top, text, size, bold, colorHex);

    public void TextCenter(double centerX, double top, string text, double size, bool bold = false, string colorHex = "#000000") =>
        Text(centerX - Measure(text, size, bold) / 2, top, text, size, bold, colorHex);

    public void Line(double x1, double y1, double x2, double y2, double width = 0.5, string colorHex = "#000000")
    {
        var col = ParseColor(colorHex, (0, 0, 0));
        Current.Ops.Append($"{Rgb(col)} RG {F(width)} w {F(x1)} {F(Y(y1))} m {F(x2)} {F(Y(y2))} l S\n");
    }

    /// <summary>A rectangle: filled if fillHex is given, stroked if strokeHex is given.</summary>
    public void Rect(double x, double top, double w, double h, string? fillHex = null, string? strokeHex = null, double width = 0.5)
    {
        var sb = Current.Ops;
        var re = $"{F(x)} {F(Y(top + h))} {F(w)} {F(h)} re";
        if (fillHex is not null && strokeHex is not null)
            sb.Append($"{Rgb(ParseColor(fillHex, (1, 1, 1)))} rg {Rgb(ParseColor(strokeHex, (0, 0, 0)))} RG {F(width)} w {re} B\n");
        else if (fillHex is not null)
            sb.Append($"{Rgb(ParseColor(fillHex, (1, 1, 1)))} rg {re} f\n");
        else if (strokeHex is not null)
            sb.Append($"{Rgb(ParseColor(strokeHex, (0, 0, 0)))} RG {F(width)} w {re} S\n");
    }

    /// <summary>Writes the pages to a new PDF file.</summary>
    public void Save(string path, string? title = null)
    {
        if (_pages.Count == 0) throw new InvalidOperationException("No pages.");
        EnsureDestFolder(path);
        using var doc = new PdfDocument();
        doc.Info.Creator = "Toolbox";
        if (!string.IsNullOrEmpty(title)) doc.Info.Title = title;
        var helv = Font(doc, "/Helvetica");
        var helvB = Font(doc, "/Helvetica-Bold");
        foreach (var p in _pages)
        {
            var page = doc.AddPage();
            page.Elements["/MediaBox"] = Numbers(doc, 0, 0, p.Width, p.Height);
            var res = new PdfDictionary(doc);
            var fonts = new PdfDictionary(doc);
            fonts.Elements["/Helv"] = helv.Reference!;
            fonts.Elements["/HelvB"] = helvB.Reference!;
            res.Elements["/Font"] = fonts;
            res.Elements["/ProcSet"] = new PdfArray(doc, new PdfName("/PDF"), new PdfName("/Text"));
            page.Elements["/Resources"] = res;
            var content = new PdfDictionary(doc);
            content.CreateStream(Encoding.Latin1.GetBytes(p.Ops.ToString()));
            doc.Internals.AddObject(content);
            page.Elements["/Contents"] = content.Reference!;
        }
        doc.Save(path);
    }

    private static PdfDictionary Font(PdfDocument doc, string baseFont)
    {
        var font = new PdfDictionary(doc);
        font.Elements.SetName("/Type", "/Font");
        font.Elements.SetName("/Subtype", "/Type1");
        font.Elements.SetName("/BaseFont", baseFont);
        font.Elements.SetName("/Encoding", "/WinAnsiEncoding");
        doc.Internals.AddObject(font);
        return font;
    }
}
