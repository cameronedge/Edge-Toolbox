using PdfSharp.Pdf;
using static Toolbox.Documents.Pdf.PdfWriteHelpers;

namespace Toolbox.Documents.Pdf;

/// <summary>How the clickable box is made visible.</summary>
public enum LinkHighlightStyle
{
    /// <summary>Link annotation with a coloured /C border only (viewers may or may not draw it).</summary>
    BorderOnly,
    /// <summary>Link annotation with its own /AP: translucent fill + border.</summary>
    LinkAppearance,
    /// <summary>
    /// Default. Link (with border + /AP) on top of a locked, non-printing, translucent Square annotation.
    /// Square appearance streams are drawn by every viewer, Bluebeam included, so the box is always visible.
    /// </summary>
    CompanionSquare,
}

/// <summary>
/// Zoom-to-area links: /Link + /GoTo /D [pageRef /FitR l b r t] in the same file, or
/// /GoToR with a relative /F file spec + /D [pageIndex /FitR l b r t] + /NewWindow false for another file.
/// </summary>
public sealed class PdfLinkWriter : IPdfLinkWriter
{
    public LinkHighlightStyle Style { get; init; } = LinkHighlightStyle.CompanionSquare;
    public double FillOpacity { get; init; } = 0.25;
    public double BorderWidth { get; init; } = 1.5;
    public string Author { get; init; } = "Toolbox";
    /// <summary>
    /// Remove the links (and highlight squares) an earlier run of this writer added (marked with
    /// <see cref="MarkerKey"/>) before adding the new ones, so re-linking a set does not stack duplicates.
    /// </summary>
    public bool RemoveExisting { get; init; }
    /// <summary>Private key set on every annotation this writer adds.</summary>
    public const string MarkerKey = "/ToolboxLink";

    private readonly Func<DateTimeOffset> _clock;
    public PdfLinkWriter() : this(() => DateTimeOffset.Now) { }
    public PdfLinkWriter(Func<DateTimeOffset> clock) { _clock = clock; }

    public Task WriteAsync(string source, string destTemp, IReadOnlyList<LinkSpec> links, CancellationToken ct = default) =>
        Task.Run(() => WithReadableSources(map =>
        {
            CheckNotSame(source, destTemp);
            EnsureDestFolder(destTemp);
            var sourceDir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(source)) ?? ".";
            using var doc = OpenModify(map(source));
            var date = PdfDate(_clock());
            if (RemoveExisting) RemoveMarked(doc);
            var remoteFrames = new Dictionary<string, List<PageFrame>>(StringComparer.OrdinalIgnoreCase);

            foreach (var l in links)
            {
                ct.ThrowIfCancellationRequested();
                if (l.SourcePage < 0 || l.SourcePage >= doc.PageCount)
                    throw new ArgumentOutOfRangeException(nameof(links), $"Link source page {l.SourcePage} is outside 0..{doc.PageCount - 1}.");
                var page = doc.Pages[l.SourcePage];
                var srcFrame = Frame(page);
                var rect = srcFrame.ToUser(l.SourceBox);
                var col = ParseColor(l.HighlightHex, (0.184, 0.502, 0.929));
                var style = StyleOf(l);

                PdfArray dest;
                PdfDictionary action = new(doc);
                if (string.IsNullOrEmpty(l.TargetFile))
                {
                    if (l.TargetPage < 0 || l.TargetPage >= doc.PageCount)
                        throw new ArgumentOutOfRangeException(nameof(links), $"Link target page {l.TargetPage} is outside 0..{doc.PageCount - 1}.");
                    var tp = doc.Pages[l.TargetPage];
                    var t = Frame(tp).ToUser(l.TargetArea);
                    dest = new PdfArray(doc, tp.Reference!, new PdfName("/FitR"),
                        new PdfReal(Math.Round(t.Left, 2)), new PdfReal(Math.Round(t.Bottom, 2)), new PdfReal(Math.Round(t.Right, 2)), new PdfReal(Math.Round(t.Top, 2)));
                    action.Elements.SetName("/S", "/GoTo");
                    action.Elements["/D"] = dest;
                }
                else
                {
                    var frames = RemoteFrames(remoteFrames, sourceDir, l.TargetFile);
                    if (l.TargetPage < 0 || l.TargetPage >= frames.Count)
                        throw new ArgumentOutOfRangeException(nameof(links), $"Link target page {l.TargetPage} is outside 0..{frames.Count - 1} of {l.TargetFile}.");
                    var t = frames[l.TargetPage].ToUser(l.TargetArea);
                    dest = new PdfArray(doc, new PdfInteger(l.TargetPage), new PdfName("/FitR"),
                        new PdfReal(Math.Round(t.Left, 2)), new PdfReal(Math.Round(t.Bottom, 2)), new PdfReal(Math.Round(t.Right, 2)), new PdfReal(Math.Round(t.Top, 2)));
                    var rel = l.TargetFile.Replace('\\', '/');
                    var fs = new PdfDictionary(doc);
                    fs.Elements.SetName("/Type", "/Filespec");
                    fs.Elements["/F"] = new PdfString(rel);
                    fs.Elements["/UF"] = new PdfString(rel, PdfStringEncoding.Unicode);
                    action.Elements.SetName("/S", "/GoToR");
                    action.Elements["/F"] = fs;
                    action.Elements["/D"] = dest;
                    action.Elements["/NewWindow"] = new PdfBoolean(false);
                }

                if (style == LinkHighlightStyle.CompanionSquare)
                    AddAnnot(doc, page, CompanionSquare(doc, rect, col, date, l.Tooltip));

                var link = new PdfDictionary(doc);
                link.Elements.SetName("/Type", "/Annot");
                link.Elements.SetName("/Subtype", "/Link");
                link.Elements["/Rect"] = RectArray(doc, rect);
                link.Elements.SetInteger("/F", 4);
                link.Elements["/NM"] = new PdfString(NewName());
                link.Elements["/M"] = new PdfString(date);
                link.Elements.SetName("/H", "/I");
                link.Elements["/C"] = ColorArray(doc, col);
                link.Elements["/Border"] = Numbers(doc, 0, 0, BorderWidth);
                var bs = new PdfDictionary(doc);
                bs.Elements["/W"] = new PdfReal(BorderWidth);
                bs.Elements.SetName("/S", "/S");
                bs.Elements.SetName("/Type", "/Border");
                link.Elements["/BS"] = bs;
                link.Elements["/A"] = action;
                link.Elements[MarkerKey] = new PdfBoolean(true);
                if (!string.IsNullOrEmpty(l.Tooltip)) link.Elements["/Contents"] = Text(l.Tooltip);
                if (style != LinkHighlightStyle.BorderOnly)
                {
                    var inner = rect.Inflate(-BorderWidth / 2);
                    var ops = $"/GS0 gs {Rgb(col)} rg {F(rect.Left)} {F(rect.Bottom)} {F(rect.Width)} {F(rect.Height)} re f\n" +
                              $"/GS1 gs {Rgb(col)} RG {F(BorderWidth)} w {F(inner.Left)} {F(inner.Bottom)} {F(inner.Width)} {F(inner.Height)} re S\n";
                    link.Elements["/AP"] = Appearance(doc, rect, ops, TwoAlphaResources(doc, style == LinkHighlightStyle.CompanionSquare ? 0 : FillOpacity));
                }
                AddAnnot(doc, page, link);
            }
            doc.Save(destTemp);
        }), ct);

    /// <summary>
    /// The link's own style ("link-appearance", "border-only"); the contract default "companion-square"
    /// (or an unknown value) falls back to this writer's <see cref="Style"/>.
    /// </summary>
    public LinkHighlightStyle StyleOf(LinkSpec l) =>
        (l.HighlightStyle ?? "").Trim().ToLowerInvariant().Replace("_", "-").Replace(" ", "-") switch
        {
            "link-appearance" or "linkappearance" => LinkHighlightStyle.LinkAppearance,
            "border-only" or "borderonly" or "border" => LinkHighlightStyle.BorderOnly,
            _ => Style,
        };

    private PdfDictionary CompanionSquare(PdfDocument doc, UserRect rect, (double R, double G, double B) col, string date, string? tip)
    {
        var d = new PdfDictionary(doc);
        d.Elements.SetName("/Type", "/Annot");
        d.Elements.SetName("/Subtype", "/Square");
        d.Elements.SetInteger("/F", 128); // Locked; no Print flag: on screen only
        d.Elements["/T"] = Text(Author);
        d.Elements["/Subj"] = new PdfString("Link Highlight");
        d.Elements["/NM"] = new PdfString(NewName());
        d.Elements["/M"] = new PdfString(date);
        d.Elements["/CreationDate"] = new PdfString(date);
        d.Elements["/C"] = ColorArray(doc, col);
        d.Elements["/IC"] = ColorArray(doc, col);
        d.Elements["/CA"] = new PdfReal(FillOpacity);
        if (!string.IsNullOrEmpty(tip)) d.Elements["/Contents"] = Text(tip);
        var bs = new PdfDictionary(doc);
        bs.Elements["/W"] = new PdfReal(0);
        bs.Elements.SetName("/S", "/S");
        bs.Elements.SetName("/Type", "/Border");
        d.Elements["/BS"] = bs;
        d.Elements["/Rect"] = RectArray(doc, rect);
        d.Elements[MarkerKey] = new PdfBoolean(true);
        var ops = $"/GS0 gs {Rgb(col)} rg {F(rect.Left)} {F(rect.Bottom)} {F(rect.Width)} {F(rect.Height)} re f\n";
        d.Elements["/AP"] = Appearance(doc, rect, ops, AlphaResources(doc, FillOpacity, multiply: false));
        return d;
    }

    /// <summary>Removes annotations marked with <see cref="MarkerKey"/> from every page. Returns how many.</summary>
    public static int RemoveMarked(PdfDocument doc)
    {
        int removed = 0;
        foreach (var page in doc.Pages)
        {
            var arr = page.Elements.GetArray("/Annots");
            if (arr is null) continue;
            for (int i = arr.Elements.Count - 1; i >= 0; i--)
            {
                var a = arr.Elements.GetDictionary(i);
                if (a is not null && a.Elements.ContainsKey(MarkerKey)) { arr.Elements.RemoveAt(i); removed++; }
            }
        }
        return removed;
    }

    private static PdfDictionary TwoAlphaResources(PdfDocument doc, double fillAlpha)
    {
        var res = new PdfDictionary(doc);
        var gss = new PdfDictionary(doc);
        foreach (var (name, a) in new[] { ("/GS0", fillAlpha), ("/GS1", 1.0) })
        {
            var gs = new PdfDictionary(doc);
            gs.Elements.SetName("/Type", "/ExtGState");
            gs.Elements["/CA"] = new PdfReal(a);
            gs.Elements["/ca"] = new PdfReal(a);
            gss.Elements[name] = gs;
        }
        res.Elements["/ExtGState"] = gss;
        res.Elements["/ProcSet"] = new PdfArray(doc, new PdfName("/PDF"));
        return res;
    }

    private static List<PageFrame> RemoteFrames(Dictionary<string, List<PageFrame>> cache, string sourceDir, string relative)
    {
        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(sourceDir, relative));
        if (cache.TryGetValue(full, out var f)) return f;
        if (!File.Exists(full)) throw new FileNotFoundException($"Link target file not found (resolved relative to the source): {full}", full);
        // Page boxes from the page tree: no page content is parsed (a 500-page target opens in well under a second).
        using var target = new PdfFileDocument(full);
        f = [];
        for (int i = 0; i < target.PageCount; i++) f.Add(target.Frame(i));
        cache[full] = f;
        return f;
    }
}
