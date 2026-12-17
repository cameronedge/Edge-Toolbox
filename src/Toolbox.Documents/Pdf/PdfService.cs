using PdfSharp.Pdf;
using static Toolbox.Documents.Pdf.PdfWriteHelpers;

namespace Toolbox.Documents.Pdf;

/// <summary>
/// PDF entry point. Reading: PdfPig (Apache-2.0). Rendering: Windows.Data.Pdf.
/// Writing: PDFsharp 6.2.4 (MIT; later versions are AGPL and must not be used).
/// </summary>
public sealed class PdfService : IPdfService
{
    public IPdfDocument Open(string path) => new PdfFileDocument(path);

    /// <summary>Same as <see cref="Open"/>, typed, for access to PrefetchAsync / Frame / SizedWords.</summary>
    public PdfFileDocument OpenFile(string path) => new(path);

    public Task ExtractPagesAsync(string source, IReadOnlyList<int> pages, string destTemp, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            CheckNotSame(source, destTemp);
            EnsureDestFolder(destTemp);
            using var src = OpenImport(source);
            using var outDoc = NewDoc();
            foreach (var p in pages)
            {
                ct.ThrowIfCancellationRequested();
                if (p < 0 || p >= src.PageCount)
                    throw new ArgumentOutOfRangeException(nameof(pages), $"Page {p} is outside 0..{src.PageCount - 1} of {source}.");
                outDoc.AddPage(src.Pages[p]);
            }
            StripDanglingLinks(outDoc);
            outDoc.Save(destTemp);
        }, ct);

    public Task MergeAsync(IReadOnlyList<string> sources, string destTemp, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            foreach (var s in sources) CheckNotSame(s, destTemp);
            EnsureDestFolder(destTemp);
            using var outDoc = NewDoc();
            foreach (var s in sources)
            {
                ct.ThrowIfCancellationRequested();
                using var src = OpenImport(s);
                for (int i = 0; i < src.PageCount; i++) outDoc.AddPage(src.Pages[i]);
            }
            StripDanglingLinks(outDoc);
            outDoc.Save(destTemp);
        }, ct);

    private static PdfDocument NewDoc()
    {
        var d = new PdfDocument();
        d.Info.Creator = "Toolbox";
        d.Options.CompressContentStreams = true;
        d.Options.UseFlateDecoderForJpegImages = PdfSharp.Pdf.PdfUseFlateDecoderForJpegImages.Never;
        return d;
    }

    /// <summary>
    /// Internal GoTo links whose target page was not copied point at nothing; remove their destination
    /// so viewers don't error. (PDFsharp re-maps links to pages that were copied.)
    /// </summary>
    private static void StripDanglingLinks(PdfDocument doc)
    {
        var pageRefs = new HashSet<PdfSharp.Pdf.Advanced.PdfReference>(doc.Pages.Cast<PdfPage>().Select(p => p.Reference!).Where(r => r is not null));
        foreach (PdfPage page in doc.Pages)
        {
            var annots = page.Elements.GetArray("/Annots");
            if (annots is null) continue;
            for (int i = annots.Elements.Count - 1; i >= 0; i--)
            {
                var a = annots.Elements.GetDictionary(i);
                if (a is null || a.Elements.GetName("/Subtype") != "/Link") continue;
                var dest = a.Elements.GetArray("/Dest") ?? a.Elements.GetDictionary("/A")?.Elements.GetArray("/D");
                var isGoTo = a.Elements.ContainsKey("/Dest") || a.Elements.GetDictionary("/A")?.Elements.GetName("/S") == "/GoTo";
                if (!isGoTo || dest is null || dest.Elements.Count == 0) continue;
                if (dest.Elements[0] is PdfSharp.Pdf.Advanced.PdfReference r && !pageRefs.Contains(r))
                    annots.Elements.RemoveAt(i);
            }
        }
    }
}
