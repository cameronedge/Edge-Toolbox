using System.Net;
using System.Net.Http.Headers;
using Toolbox.Documents;

namespace Toolbox.Tools.CutSheets;

public sealed record DownloadOutcome(bool Ok, string Url, string Reason, string? TempPath = null, int Pages = 0, long Bytes = 0);

/// <summary>
/// Downloads manufacturer PDFs with the skill's rules: a real PDF ("%PDF-" header), 3 MB or less, 1-2 pages,
/// and the model must be readable on page 1 (PDF text, else Windows OCR). If any check is unsure, the file is
/// skipped. At most <see cref="MaxTries"/> downloads per item. Files land in the run's work folder only.
/// </summary>
public sealed class CutSheetDownloader
{
    public const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly HttpClient _http;
    private readonly IPdfService _pdf;
    private readonly IOcrService? _ocr;

    public CutSheetDownloader(HttpClient http, IPdfService pdf, IOcrService? ocr)
    {
        _http = http;
        _pdf = pdf;
        _ocr = ocr;
    }

    public long MaxBytes { get; init; } = 3L * 1024 * 1024;
    public int MaxPages { get; init; } = 2;
    public int MaxTries { get; init; } = 2;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

    public static HttpClient CreateHttpClient(HttpMessageHandler? handler = null)
    {
        var h = handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            AutomaticDecompression = DecompressionMethods.All,
        };
        var c = new HttpClient(h, disposeHandler: handler is null) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        return c;
    }

    /// <summary>Tries candidate URLs in order, at most MaxTries downloads. Returns the first that passes, plus every attempt.</summary>
    public async Task<(DownloadOutcome? Accepted, IReadOnlyList<DownloadOutcome> Attempts)> TryCandidatesAsync(
        IEnumerable<string> urls, string model, string workFolder, CancellationToken ct = default)
    {
        var attempts = new List<DownloadOutcome>();
        foreach (var url in urls.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (attempts.Count >= MaxTries) break;
            var r = await DownloadAsync(url, model, workFolder, ct).ConfigureAwait(false);
            attempts.Add(r);
            if (r.Ok) return (r, attempts);
        }
        return (null, attempts);
    }

    /// <summary>One download + all checks. Never throws for network or file problems: the reason is returned.</summary>
    public async Task<DownloadOutcome> DownloadAsync(string url, string model, string workFolder, CancellationToken ct = default)
    {
        url = url.Trim().Replace(" ", "%20");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return new(false, url, "not a web address");

        byte[] data;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd(BrowserUserAgent);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/pdf"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*", 0.8));
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return new(false, url, $"HTTP {(int)resp.StatusCode}");
            if (resp.Content.Headers.ContentLength is long len && len > MaxBytes) return new(false, url, $"too big ({len / 1048576.0:0.0} MB)");
            await using var s = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[81920];
            int n;
            while ((n = await s.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > MaxBytes) return new(false, url, $"too big (over {MaxBytes / 1048576.0:0.#} MB)");
            }
            data = ms.ToArray();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(false, url, "timed out"); }
        catch (HttpRequestException e) { return new(false, url, "download failed: " + e.Message); }

        return await CheckAsync(url, data, model, workFolder, ct).ConfigureAwait(false);
    }

    /// <summary>The checks on bytes already downloaded (public for tests and for PDFs dropped in by hand).</summary>
    public async Task<DownloadOutcome> CheckAsync(string url, byte[] data, string model, string workFolder, CancellationToken ct = default)
    {
        if (data.Length < 5 || data[0] != '%' || data[1] != 'P' || data[2] != 'D' || data[3] != 'F' || data[4] != '-')
            return new(false, url, "not a PDF");
        if (data.Length > MaxBytes) return new(false, url, $"too big ({data.Length / 1048576.0:0.0} MB)");

        Directory.CreateDirectory(workFolder);
        var temp = Path.Combine(workFolder, "dl-" + Guid.NewGuid().ToString("N")[..10] + ".pdf");
        await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await fs.WriteAsync(data, ct).ConfigureAwait(false);

        int pages;
        try
        {
            using var doc = _pdf.Open(temp);
            pages = doc.PageCount;
            if (pages < 1 || pages > MaxPages) return new(false, url, $"{pages} pages (max {MaxPages})", null, pages, data.Length);
            var found = await ModelOnPageAsync(doc, 0, model, ct).ConfigureAwait(false);
            if (found is not true)
                return new(false, url, found is null ? "couldn't read page 1 to confirm the model" : "model not found on page 1", null, pages, data.Length);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new(false, url, "unreadable PDF: " + e.Message);
        }
        return new(true, url, "ok", temp, pages, data.Length);
    }

    /// <summary>True = model seen; false = page read but no model; null = couldn't read the page (no text, no OCR).</summary>
    public async Task<bool?> ModelOnPageAsync(IPdfDocument doc, int pageIndex, string model, CancellationToken ct)
    {
        var terms = HighlightSpec.ModelTerms(model);
        if (terms.Count == 0) return null;
        var words = doc.Words(pageIndex);
        if (TermFinder.Find(words, terms).Any()) return true;
        if (_ocr is null) return words.Count > 0 ? false : null;
        var ocrWords = await OcrPageAsync(doc, pageIndex, _ocr, ct).ConfigureAwait(false);
        if (TermFinder.Find(ocrWords, terms).Any()) return true;
        return words.Count > 0 || ocrWords.Count > 0 ? false : null;
    }

    /// <summary>OCR of a whole page at 200 dpi; boxes in page points.</summary>
    public static async Task<IReadOnlyList<PdfWord>> OcrPageAsync(IPdfDocument doc, int pageIndex, IOcrService ocr, CancellationToken ct)
    {
        var (w, _) = doc.PageSize(pageIndex);
        int px = (int)Math.Clamp(Math.Round(w * 200 / 72.0), 200, 4000);
        var png = await doc.RenderPngAsync(pageIndex, px, null, ct).ConfigureAwait(false);
        return await ocr.ReadAsync(png, pageIndex, px / w, ct).ConfigureAwait(false);
    }
}
