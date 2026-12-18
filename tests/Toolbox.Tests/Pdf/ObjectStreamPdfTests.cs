using Toolbox.Documents;
using Toolbox.Documents.Pdf;

namespace Toolbox.Tests.Pdf;

/// <summary>
/// The Golden Hotel "Level 1 Drawings (100_ DDs)" set uses object streams that PDFsharp 6.2.4 can't follow
/// ("The given key '56 0' was not present"). Pages 17-22 and 28-34 failed in the WO Package Builder on 2026-12-18.
/// The writers now fall back to a plain PdfPig re-save of that source. Skipped when the fixture isn't on this PC.
/// </summary>
public class ObjectStreamPdfTests
{
    private const string Level1 = @"C:\dev\Toolbox-fixtures\GoldenHotel\Level1\06_The Golden Hotel - Level 1 Drawings (100_ DDs).pdf";

    [Fact]
    public async Task Extract_pages_from_object_stream_pdf_falls_back_and_keeps_content()
    {
        if (!File.Exists(Level1)) return;
        var dest = Path.Combine(TestPdf.TempDir(), "out.pdf");
        var source = Level1;
        var before = File.GetLastWriteTimeUtc(source);

        await new PdfService().ExtractPagesAsync(source, [0, 16, 17, 33], dest);

        using var outDoc = UglyToad.PdfPig.PdfDocument.Open(dest);
        using var orig = UglyToad.PdfPig.PdfDocument.Open(source);
        Assert.Equal(4, outDoc.NumberOfPages);
        Assert.Equal(orig.GetPage(17).GetWords().Count(), outDoc.GetPage(2).GetWords().Count());
        Assert.Equal(before, File.GetLastWriteTimeUtc(source)); // source only read
    }

    /// <summary>
    /// The project's "- Copy.pdf" of the same set: PDFsharp fails on package 4 (sheets 13-18) with '281 0'
    /// even after a PdfPig re-save (WO Package Builder, 2026-12-18 15:05, "Built 1 of 12 packages").
    /// Those outputs are now built by PdfPig.
    /// </summary>
    [Fact]
    public async Task Twelve_overlapping_packages_all_build_with_matching_text()
    {
        const string copy = @"C:\dev\Toolbox-fixtures\GoldenHotel\Level1\copy-current.pdf";
        if (!File.Exists(copy)) return;
        var dir = TestPdf.TempDir();
        var outs = Enumerable.Range(0, 12).Select(k => new PdfAssembly(Path.Combine(dir, $"p{k}.pdf"),
            [new PdfPart(copy, Enumerable.Range(k * 4, 6).Where(i => i < 54).ToList())], $"WO {k}")).ToList();
        var svc = new PdfService();
        int reported = 0;
        await svc.AssembleAsync(outs, new Progress<int>(n => reported = Math.Max(reported, n)));

        Assert.True(svc.FallbackCount > 0); // the bug still exists in PDFsharp 6.2.4; the fallback is what makes this pass
        using var orig = UglyToad.PdfPig.PdfDocument.Open(copy);
        for (int k = 0; k < 12; k++)
        {
            using var d = UglyToad.PdfPig.PdfDocument.Open(outs[k].DestTemp);
            Assert.Equal(6, d.NumberOfPages);
            Assert.Equal(orig.GetPage(k * 4 + 6).GetWords().Count(), d.GetPage(6).GetWords().Count());
        }
    }

    [Fact]
    public async Task Assemble_and_markups_work_on_object_stream_pdf()
    {
        if (!File.Exists(Level1)) return;
        var dir = TestPdf.TempDir();
        var a = Path.Combine(dir, "a.pdf");
        var b = Path.Combine(dir, "b.pdf");
        await new PdfService().AssembleAsync([
            new PdfAssembly(a, [new PdfPart(Level1, [16, 18])]),
            new PdfAssembly(b, [new PdfPart(Level1, [30])]),
        ]);
        using (var da = UglyToad.PdfPig.PdfDocument.Open(a)) Assert.Equal(2, da.NumberOfPages);
        using (var db = UglyToad.PdfPig.PdfDocument.Open(b)) Assert.Equal(1, db.NumberOfPages);

        var red = Path.Combine(dir, "red.pdf");
        await new PdfMarkupWriter().WriteAsync(Level1, red,
            [new Markup(MarkupKind.Cloud, 16, new RectPt(100, 100, 200, 100), "check", "Test")]);
        using var dr = UglyToad.PdfPig.PdfDocument.Open(red);
        Assert.Equal(54, dr.NumberOfPages);
        Assert.NotEmpty(dr.GetPage(17).ExperimentalAccess.GetAnnotations());
    }
}
