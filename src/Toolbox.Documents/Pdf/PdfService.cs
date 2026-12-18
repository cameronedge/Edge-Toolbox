using PdfSharp.Pdf;
using static Toolbox.Documents.Pdf.PdfWriteHelpers;

namespace Toolbox.Documents.Pdf;

/// <summary>Pages of one source PDF (0-based; null = all pages).</summary>
public sealed record PdfPart(string Source, IReadOnlyList<int>? Pages = null);

/// <summary>One output PDF made of parts, written to a temp path.</summary>
public sealed record PdfAssembly(string DestTemp, IReadOnlyList<PdfPart> Parts, string? Title = null);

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
        AssembleAsync([new PdfAssembly(destTemp, [new PdfPart(source, pages)])], null, ct);

    public Task MergeAsync(IReadOnlyList<string> sources, string destTemp, CancellationToken ct = default) =>
        AssembleAsync([new PdfAssembly(destTemp, sources.Select(s => new PdfPart(s)).ToList())], null, ct);

    /// <summary>
    /// Builds several output PDFs from parts of other PDFs, opening each source only once (a 450 MB arch set
    /// takes seconds to open, so a per-package open would dominate). Parts with null Pages copy every page.
    /// PDFsharp 6.2.4 can't copy some pages out of some arch sets ("The given key 'N 0' was not present"),
    /// even after a re-save; an output that fails that way is built by PdfPig instead (same pages and text;
    /// it may be larger and may drop some annotations).
    /// </summary>
    public Task AssembleAsync(IReadOnlyList<PdfAssembly> outputs, IProgress<int>? progress = null, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            var sources = new Dictionary<string, PdfDocument>(StringComparer.OrdinalIgnoreCase);
            var bytes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            try
            {
                int done = 0;
                foreach (var o in outputs)
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var part in o.Parts) CheckNotSame(part.Source, o.DestTemp);
                    EnsureDestFolder(o.DestTemp);
                    try
                    {
                        BuildWithPdfSharp(o, sources, ct);
                    }
                    catch (Exception e) when (IsPdfSharpReadBug(e))
                    {
                        BuildWithPdfPig(o, bytes, ct);
                        FallbackCount++;
                    }
                    progress?.Report(++done);
                }
            }
            finally
            {
                foreach (var s in sources.Values) s.Dispose();
            }
        }, ct);

    /// <summary>Outputs built by the PdfPig fallback since this service was created (for logs and tests).</summary>
    public int FallbackCount { get; private set; }

    private static void BuildWithPdfSharp(PdfAssembly o, Dictionary<string, PdfDocument> sources, CancellationToken ct)
    {
        using var outDoc = NewDoc();
        if (!string.IsNullOrEmpty(o.Title)) outDoc.Info.Title = o.Title;
        foreach (var part in o.Parts)
        {
            var full = System.IO.Path.GetFullPath(part.Source);
            if (!sources.TryGetValue(full, out var src)) sources[full] = src = OpenImport(full);
            var pages = part.Pages ?? Enumerable.Range(0, src.PageCount).ToList();
            foreach (var p in pages)
            {
                ct.ThrowIfCancellationRequested();
                if (p < 0 || p >= src.PageCount)
                    throw new ArgumentOutOfRangeException(nameof(o), $"Page {p} is outside 0..{src.PageCount - 1} of {part.Source}.");
                outDoc.AddPage(src.Pages[p]);
            }
        }
        StripDanglingLinks(outDoc);
        outDoc.Save(o.DestTemp);
    }

    private static void BuildWithPdfPig(PdfAssembly o, Dictionary<string, byte[]> bytes, CancellationToken ct)
    {
        var files = new List<byte[]>();
        var pageLists = new List<IReadOnlyList<int>>();
        foreach (var part in o.Parts)
        {
            ct.ThrowIfCancellationRequested();
            var full = System.IO.Path.GetFullPath(part.Source);
            if (!bytes.TryGetValue(full, out var b))
            {
                using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var ms = new MemoryStream();
                fs.CopyTo(ms);
                bytes[full] = b = ms.ToArray();
            }
            using var check = UglyToad.PdfPig.PdfDocument.Open(b);
            var count = check.NumberOfPages;
            var pages = part.Pages ?? Enumerable.Range(0, count).ToList();
            foreach (var p in pages)
                if (p < 0 || p >= count)
                    throw new ArgumentOutOfRangeException(nameof(o), $"Page {p} is outside 0..{count - 1} of {part.Source}.");
            files.Add(b);
            pageLists.Add(pages.Select(p => p + 1).ToList()); // PdfPig pages are 1-based
        }
        var result = UglyToad.PdfPig.Writer.PdfMerger.Merge(files, pageLists);
        using var outFs = new FileStream(o.DestTemp, FileMode.Create, FileAccess.Write); // safe-write-ok: DestTemp is the tool's own temp output, placed later by SafeFileWriter
        outFs.Write(result, 0, result.Length);
    }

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
