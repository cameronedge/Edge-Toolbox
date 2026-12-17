using PdfSharp.Pdf;
using Toolbox.Documents;
using Toolbox.Documents.Pdf;
using static Toolbox.Tests.Pdf.TestPdf;

namespace Toolbox.Tests.Pdf;

/// <summary>P1 contract additions: Markup.FontSize, LinkSpec.HighlightStyle, IPdfDocument.PrefetchAsync, PdfService.AssembleAsync, PdfComposer.</summary>
public class P1ContractTests
{
    private static List<PdfDictionary> Annots(string path, int page = 0)
    {
        using var doc = PdfSharp.Pdf.IO.PdfReader.Open(path, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        var arr = doc.Pages[page].Elements.GetArray("/Annots");
        return arr is null ? [] : Enumerable.Range(0, arr.Elements.Count).Select(i => arr.Elements.GetDictionary(i)!).ToList();
    }

    [Fact]
    public async Task Markup_font_size_is_used()
    {
        var dir = TempDir();
        var src = Create(Path.Combine(dir, "s.pdf"), new PageSpec());
        var dest = Path.Combine(dir, "d.pdf");
        await new PdfMarkupWriter().WriteAsync(src, dest,
        [
            new Markup(MarkupKind.Text, 0, new RectPt(50, 50, 200, 20), "default"),
            new Markup(MarkupKind.Callout, 0, new RectPt(50, 200, 200, 20), "big", LeaderTo: (400, 400), FontSize: 14),
        ]);
        var a = Annots(dest);
        Assert.Contains("/Helv 9 Tf", a[0].Elements.GetString("/DA"));
        Assert.Contains("/Helv 14 Tf", a[1].Elements.GetString("/DA"));
        Assert.Contains("14pt", a[1].Elements.GetString("/DS"));
    }

    [Theory]
    [InlineData("companion-square", 2)]
    [InlineData("link-appearance", 1)]
    [InlineData("border-only", 1)]
    public async Task Link_highlight_style_per_link(string style, int annots)
    {
        var dir = TempDir();
        var src = Create(Path.Combine(dir, "s.pdf"), new PageSpec(), new PageSpec());
        var dest = Path.Combine(dir, "d.pdf");
        await new PdfLinkWriter().WriteAsync(src, dest, [new LinkSpec(0, new RectPt(10, 10, 50, 20), 1, new RectPt(0, 0, 300, 300), HighlightStyle: style)]);
        var a = Annots(dest);
        Assert.Equal(annots, a.Count);
        var link = a.Single(x => x.Elements.GetName("/Subtype") == "/Link");
        Assert.Equal(style != "border-only", link.Elements.ContainsKey("/AP"));
    }

    [Fact]
    public async Task Prefetch_through_the_interface()
    {
        var dir = TempDir();
        var src = Create(Path.Combine(dir, "s.pdf"), new PageSpec(1224, 792, Texts: [new("A7.30", 1100, 40, 40)]));
        using IPdfDocument doc = new PdfService().Open(src);
        await doc.PrefetchAsync();
        Assert.Equal("A7.30", doc.SheetNumber(0));
    }

    [Fact]
    public async Task Assemble_opens_each_source_once_and_keeps_order()
    {
        var dir = TempDir();
        var a = Create(Path.Combine(dir, "a.pdf"), new PageSpec(Texts: [new("AAA", 100, 700)]));
        var b = Create(Path.Combine(dir, "b.pdf"), new PageSpec(Texts: [new("B0", 100, 700)]), new PageSpec(Texts: [new("B1", 100, 700)]), new PageSpec(Texts: [new("B2", 100, 700)]));
        var o1 = Path.Combine(dir, "o1.pdf");
        var o2 = Path.Combine(dir, "o2.pdf");
        await new PdfService().AssembleAsync(
        [
            new PdfAssembly(o1, [new PdfPart(a), new PdfPart(b, [2, 0])]),
            new PdfAssembly(o2, [new PdfPart(b, [1])], "Two"),
        ]);
        using (var d1 = new PdfService().Open(o1))
            Assert.Equal(["AAA", "B2", "B0"], Enumerable.Range(0, 3).Select(i => d1.Words(i).Single().Text));
        using (var d2 = new PdfService().Open(o2))
            Assert.Equal("B1", d2.Words(0).Single().Text);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new PdfService().AssembleAsync([new PdfAssembly(Path.Combine(dir, "x.pdf"), [new PdfPart(a, [5])])]));
    }

    [Fact]
    public void Composer_text_lands_where_asked()
    {
        var dir = TempDir();
        var c = new PdfComposer();
        c.AddPage();
        c.Text(72, 100, "Hello (world) °", 12, bold: true);
        c.Rect(72, 200, 100, 50, fillHex: "#EEEEEE", strokeHex: "#000000");
        c.AddPage(PdfComposer.TabloidWidth, PdfComposer.TabloidHeight);
        c.TextRight(700, 50, "Right", 10);
        c.SelectPage(0);
        c.Text(72, 300, "Later", 10);
        var path = Path.Combine(dir, "c.pdf");
        c.Save(path, "T");
        using var doc = new PdfService().Open(path);
        Assert.Equal(2, doc.PageCount);
        Assert.Equal((792.0, 1224.0), doc.PageSize(1));
        var hello = doc.Words(0).First(w => w.Text == "Hello");
        Assert.InRange(hello.Box.X, 71, 74);
        Assert.InRange(hello.Box.Y, 99, 104);
        Assert.Contains(doc.Words(0), w => w.Text == "Later");
        Assert.Contains(doc.Words(0), w => w.Text == "(world)");
        var right = doc.Words(1).Single();
        Assert.InRange(right.Box.X + right.Box.W, 697, 702);
    }
}
