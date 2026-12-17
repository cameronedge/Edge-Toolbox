using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Toolbox.Documents.Ocr;

/// <summary>
/// OCR with the engine built into Windows (Windows.Media.Ocr). Images bigger than the engine's
/// MaxImageDimension are read in overlapping tiles. Word boxes come back in page points (top-left).
/// </summary>
public sealed class WindowsOcrService : IOcrService
{
    private const int Overlap = 200;
    private readonly OcrEngine _engine;

    public WindowsOcrService()
    {
        _engine = OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"))
                  ?? OcrEngine.TryCreateFromUserProfileLanguages()
                  ?? throw new InvalidOperationException("No Windows OCR language is installed (Settings > Time & language > Language).");
    }

    public static bool IsAvailable => OcrEngine.AvailableRecognizerLanguages.Count > 0;

    public Task<IReadOnlyList<PdfWord>> ReadAsync(byte[] png, int page, double pxPerPt, CancellationToken ct = default, (double X, double Y)? origin = null) =>
        ReadAsync(png, page, pxPerPt, origin?.X ?? 0, origin?.Y ?? 0, ct);

    /// <summary>
    /// As <see cref="IOcrService.ReadAsync"/>, for an image of a page region: (originXPt, originYPt) is the
    /// region's top-left corner on the page, so boxes come back in whole-page points.
    /// </summary>
    public async Task<IReadOnlyList<PdfWord>> ReadAsync(byte[] png, int page, double pxPerPt, double originXPt, double originYPt, CancellationToken ct = default)
    {
        if (pxPerPt <= 0) throw new ArgumentOutOfRangeException(nameof(pxPerPt));
        using var ms = new InMemoryRandomAccessStream();
        await ms.WriteAsync(png.AsBuffer()).AsTask(ct).ConfigureAwait(false);
        ms.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(ms).AsTask(ct).ConfigureAwait(false);
        int w = (int)decoder.PixelWidth, h = (int)decoder.PixelHeight;
        int max = (int)OcrEngine.MaxImageDimension;

        var words = new List<PdfWord>();
        int step = Math.Max(1, max - Overlap);
        for (int ty = 0; ty < h; ty += step)
        {
            for (int tx = 0; tx < w; tx += step)
            {
                ct.ThrowIfCancellationRequested();
                int tw = Math.Min(max, w - tx), th = Math.Min(max, h - ty);
                var transform = new BitmapTransform { Bounds = new BitmapBounds { X = (uint)tx, Y = (uint)ty, Width = (uint)tw, Height = (uint)th } };
                using var bmp = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                    ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct).ConfigureAwait(false);
                var result = await _engine.RecognizeAsync(bmp).AsTask(ct).ConfigureAwait(false);
                foreach (var line in result.Lines)
                    foreach (var word in line.Words)
                    {
                        var r = word.BoundingRect;
                        var box = new RectPt(originXPt + (tx + r.X) / pxPerPt, originYPt + (ty + r.Y) / pxPerPt, r.Width / pxPerPt, r.Height / pxPerPt);
                        if (!IsDuplicate(words, word.Text, box)) words.Add(new PdfWord(word.Text, page, box));
                    }
                if (tx + tw >= w) break;
            }
            if (ty + Math.Min(max, h - ty) >= h) break;
        }
        return words;
    }

    /// <summary>Tile overlaps read the same word twice; keep the first.</summary>
    private static bool IsDuplicate(List<PdfWord> words, string text, RectPt b)
    {
        for (int i = words.Count - 1; i >= 0 && i >= words.Count - 400; i--)
        {
            var o = words[i];
            if (o.Text != text) continue;
            double ix = Math.Max(0, Math.Min(o.Box.X + o.Box.W, b.X + b.W) - Math.Max(o.Box.X, b.X));
            double iy = Math.Max(0, Math.Min(o.Box.Y + o.Box.H, b.Y + b.H) - Math.Max(o.Box.Y, b.Y));
            if (ix * iy > 0.5 * Math.Min(o.Box.W * o.Box.H, b.W * b.H)) return true;
        }
        return false;
    }
}
