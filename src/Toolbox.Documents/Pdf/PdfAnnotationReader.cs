using UglyToad.PdfPig.Tokens;
using Pig = UglyToad.PdfPig;

namespace Toolbox.Documents.Pdf;

/// <summary>An annotation already in a PDF (Bluebeam markups, links ...). Box in the API frame (points, top-left, displayed).</summary>
public sealed record PdfAnnotationInfo(int Page, string Subtype, RectPt Box, string? ColorHex, string? Contents, string? Author,
    string? Intent, string? Name);

/// <summary>Reads the annotations of a PDF with PdfPig (read-only; the file is opened shared).</summary>
public static class PdfAnnotationReader
{
    public static IReadOnlyList<PdfAnnotationInfo> Read(string path, int? page = null)
    {
        var list = new List<PdfAnnotationInfo>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var doc = Pig.PdfDocument.Open(fs, new Pig.ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
        int from = page ?? 0, to = page ?? doc.NumberOfPages - 1;
        for (int i = from; i <= to && i < doc.NumberOfPages; i++)
        {
            var p = doc.GetPage(i + 1);
            var frame = PdfFileDocument.FrameOf(p);
            foreach (var a in p.GetAnnotations())
            {
                var d = a.AnnotationDictionary;
                var r = RawRect(d) ?? a.Rectangle; // /Rect as written (PdfPig may hand back a rotated rectangle)
                var box = frame.FromUser(new UserRect(Math.Min(r.Left, r.Right), Math.Min(r.Bottom, r.Top), Math.Max(r.Left, r.Right), Math.Max(r.Bottom, r.Top)));
                list.Add(new PdfAnnotationInfo(i, NameOf(d, "Subtype") ?? a.Type.ToString(), box, Color(d), a.Content,
                    Str(d, "T"), NameOf(d, "IT"), a.Name));
            }
        }
        return list;
    }

    private static UglyToad.PdfPig.Core.PdfRectangle? RawRect(DictionaryToken d)
    {
        if (!d.TryGet(NameToken.Create("Rect"), out var t) || t is not ArrayToken a || a.Data.Count != 4) return null;
        var v = a.Data.Select(x => x is NumericToken n ? n.Double : double.NaN).ToArray();
        if (v.Any(double.IsNaN)) return null;
        return new UglyToad.PdfPig.Core.PdfRectangle(v[0], v[1], v[2], v[3]);
    }

    private static string? NameOf(DictionaryToken d, string key) =>
        d.TryGet(NameToken.Create(key), out var t) && t is NameToken n ? n.Data : null;

    private static string? Str(DictionaryToken d, string key) =>
        d.TryGet(NameToken.Create(key), out var t) ? t switch
        {
            StringToken s => s.Data,
            HexToken h => h.Data,
            _ => null,
        } : null;

    private static string? Color(DictionaryToken d)
    {
        if (!d.TryGet(NameToken.Create("C"), out var t) || t is not ArrayToken arr || arr.Data.Count != 3) return null;
        var v = arr.Data.Select(x => x is NumericToken n ? n.Double : double.NaN).ToArray();
        if (v.Any(double.IsNaN)) return null;
        return "#" + string.Concat(v.Select(x => ((int)Math.Round(Math.Clamp(x, 0, 1) * 255)).ToString("X2")));
    }
}
