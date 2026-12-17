using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Storage.Streams;
using WinPdf = Windows.Data.Pdf;

namespace Toolbox.Documents.Pdf;

/// <summary>
/// Renders pages with the PDF engine built into Windows (Windows.Data.Pdf). A region is rendered with
/// SourceRect, so a 10 800 px crop never needs the whole page bitmap.
/// </summary>
internal sealed class WinPdfRenderer : IDisposable
{
    private const double DipPerPt = 96.0 / 72.0;
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WinPdf.PdfDocument? _doc;
    private IRandomAccessStream? _stream;

    public WinPdfRenderer(string path) { _path = path; }

    private async Task<WinPdf.PdfDocument> DocAsync()
    {
        if (_doc is not null) return _doc;
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(_path);
            _doc = await WinPdf.PdfDocument.LoadFromFileAsync(file);
        }
        catch (Exception) when (_doc is null)
        {
            // Some locations (e.g. certain sync-client folders) refuse StorageFile; fall back to a plain stream.
            var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            _stream = fs.AsRandomAccessStream();
            _doc = await WinPdf.PdfDocument.LoadFromStreamAsync(_stream);
        }
        return _doc;
    }

    /// <param name="pageSizePt">Displayed page size in points (used to scale the region).</param>
    public async Task<byte[]> RenderPngAsync(int pageIndex, int widthPx, RectPt? region, (double W, double H) pageSizePt, CancellationToken ct)
    {
        if (widthPx <= 0) throw new ArgumentOutOfRangeException(nameof(widthPx));
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var doc = await DocAsync().ConfigureAwait(false);
            if (pageIndex < 0 || pageIndex >= doc.PageCount) throw new ArgumentOutOfRangeException(nameof(pageIndex));
            using var page = doc.GetPage((uint)pageIndex);
            var size = page.Size; // DIPs, displayed (rotation applied)
            var opts = new WinPdf.PdfPageRenderOptions
            {
                BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255),
                BitmapEncoderId = Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
            };
            double srcW = size.Width, srcH = size.Height;
            if (region is { } r)
            {
                // Region is in points relative to the displayed page; Windows wants DIPs of the same frame.
                double sx = size.Width / pageSizePt.W, sy = size.Height / pageSizePt.H;
                if (!double.IsFinite(sx) || sx <= 0) sx = sy = DipPerPt;
                double x = Math.Clamp(r.X * sx, 0, size.Width), y = Math.Clamp(r.Y * sy, 0, size.Height);
                double w = Math.Clamp(r.W * sx, 1, size.Width - x), h = Math.Clamp(r.H * sy, 1, size.Height - y);
                opts.SourceRect = new Windows.Foundation.Rect(x, y, w, h);
                srcW = w; srcH = h;
            }
            opts.DestinationWidth = (uint)widthPx;
            opts.DestinationHeight = (uint)Math.Max(1, Math.Round(widthPx * srcH / srcW));
            using var ms = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(ms, opts).AsTask(ct).ConfigureAwait(false);
            var bytes = new byte[ms.Size];
            using (var input = ms.GetInputStreamAt(0))
            using (var reader = new DataReader(input))
            {
                await reader.LoadAsync((uint)ms.Size).AsTask(ct).ConfigureAwait(false);
                reader.ReadBytes(bytes);
            }
            return bytes;
        }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        _doc = null;
        _stream?.Dispose();
        _gate.Dispose();
    }
}
