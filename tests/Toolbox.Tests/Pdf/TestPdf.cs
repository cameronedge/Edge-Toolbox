using System.Globalization;
using System.Text;
using PdfSharp.Pdf;

namespace Toolbox.Tests.Pdf;

/// <summary>Builds small PDFs for tests: base-14 Helvetica text placed in raw PDF user space.</summary>
internal static class TestPdf
{
    public sealed record Text(string Value, double UserX, double UserY, double Size = 12);

    public sealed record PageSpec(double Width = 612, double Height = 792, int Rotate = 0, double OffsetX = 0, double OffsetY = 0, IReadOnlyList<Text>? Texts = null, string? Raw = null);

    public static string Create(string path, params PageSpec[] pages)
    {
        var doc = new PdfDocument();
        var font = new PdfDictionary(doc);
        font.Elements.SetName("/Type", "/Font");
        font.Elements.SetName("/Subtype", "/Type1");
        font.Elements.SetName("/BaseFont", "/Helvetica");
        font.Elements.SetName("/Encoding", "/WinAnsiEncoding");
        doc.Internals.AddObject(font);
        foreach (var spec in pages)
        {
            var p = doc.AddPage();
            p.MediaBox = new PdfRectangle(new PdfSharp.Drawing.XPoint(spec.OffsetX, spec.OffsetY), new PdfSharp.Drawing.XPoint(spec.OffsetX + spec.Width, spec.OffsetY + spec.Height));
            if (spec.Rotate != 0) p.Elements.SetInteger("/Rotate", spec.Rotate);
            var res = new PdfDictionary(doc);
            var fonts = new PdfDictionary(doc);
            fonts.Elements["/F1"] = font.Reference!;
            res.Elements["/Font"] = fonts;
            p.Elements["/Resources"] = res;
            var sb = new StringBuilder();
            foreach (var t in spec.Texts ?? [])
                sb.Append(CultureInfo.InvariantCulture, $"BT /F1 {t.Size} Tf 1 0 0 1 {t.UserX} {t.UserY} Tm ({t.Value}) Tj ET\n");
            if (spec.Raw is not null) sb.Append(spec.Raw).Append('\n');
            var content = new PdfDictionary(doc);
            doc.Internals.AddObject(content);
            content.CreateStream(Encoding.ASCII.GetBytes(sb.ToString()));
            p.Elements["/Contents"] = content.Reference!;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        doc.Save(path);
        return path;
    }

    public static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "toolbox-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    /// <summary>Width and height from a PNG header.</summary>
    public static (int W, int H) PngSize(byte[] png)
    {
        Assert.True(png.Length > 24 && png[1] == (byte)'P' && png[2] == (byte)'N' && png[3] == (byte)'G', "not a PNG");
        int Be(int o) => (png[o] << 24) | (png[o + 1] << 16) | (png[o + 2] << 8) | png[o + 3];
        return (Be(16), Be(20));
    }

    public static double[] Numbers(PdfArray a) => a.Elements.Select(e => e switch
    {
        PdfReal r => r.Value,
        PdfInteger i => i.Value,
        _ => double.NaN,
    }).ToArray();

    public static PdfDocument OpenRead(string path) =>
        PdfSharp.Pdf.IO.PdfReader.Open(path, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);

    public static List<PdfDictionary> Annots(PdfDocument doc, int page)
    {
        var arr = doc.Pages[page].Elements.GetArray("/Annots");
        if (arr is null) return [];
        return Enumerable.Range(0, arr.Elements.Count).Select(i => arr.Elements.GetDictionary(i)!).ToList();
    }

    public static string Sha(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
}
