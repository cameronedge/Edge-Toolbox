using System.Runtime.InteropServices.WindowsRuntime;
using Toolbox.Documents;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Toolbox.Tools.ShopReview;

/// <summary>
/// Where a page has "ink" (lines, hatching, text), from a low-res render: a summed-area table of dark
/// pixels so the placer can ask "how much of this box is drawn on?" in O(1). Page points, top-left origin.
/// </summary>
public sealed class InkMap
{
    private readonly long[] _sum; // (w+1)*(h+1) summed-area table of dark pixels
    private readonly int _w, _h;
    private readonly double _pxPerPtX, _pxPerPtY;

    public static InkMap Empty { get; } = new(new bool[1, 1], 1, 1);

    /// <param name="dark">[x, y] dark pixel flags.</param>
    public InkMap(bool[,] dark, double pageW, double pageH)
    {
        _w = dark.GetLength(0); _h = dark.GetLength(1);
        _pxPerPtX = _w / Math.Max(1, pageW); _pxPerPtY = _h / Math.Max(1, pageH);
        _sum = new long[(_w + 1) * (_h + 1)];
        for (int y = 0; y < _h; y++)
        {
            long row = 0;
            for (int x = 0; x < _w; x++)
            {
                if (dark[x, y]) row++;
                _sum[(y + 1) * (_w + 1) + x + 1] = _sum[y * (_w + 1) + x + 1] + row;
            }
        }
        IsEmpty = _sum[^1] == 0;
    }

    public bool IsEmpty { get; }

    /// <summary>Fraction (0..1) of the box's pixels that are dark.</summary>
    public double Coverage(RectPt r)
    {
        if (IsEmpty) return 0;
        int x0 = Math.Clamp((int)Math.Floor(r.X * _pxPerPtX), 0, _w), x1 = Math.Clamp((int)Math.Ceiling((r.X + r.W) * _pxPerPtX), 0, _w);
        int y0 = Math.Clamp((int)Math.Floor(r.Y * _pxPerPtY), 0, _h), y1 = Math.Clamp((int)Math.Ceiling((r.Y + r.H) * _pxPerPtY), 0, _h);
        long area = (long)(x1 - x0) * (y1 - y0);
        if (area <= 0) return 0;
        long s = _sum[y1 * (_w + 1) + x1] - _sum[y0 * (_w + 1) + x1] - _sum[y1 * (_w + 1) + x0] + _sum[y0 * (_w + 1) + x0];
        return (double)s / area;
    }

    /// <summary>Decodes a page render (PNG) with the Windows imaging codecs; pixels darker than the threshold are ink.</summary>
    public static async Task<InkMap> FromPngAsync(byte[] png, double pageW, double pageH, int threshold = 200, CancellationToken ct = default)
    {
        using var ms = new InMemoryRandomAccessStream();
        await ms.WriteAsync(png.AsBuffer()).AsTask(ct).ConfigureAwait(false);
        ms.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(ms).AsTask(ct).ConfigureAwait(false);
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct).ConfigureAwait(false);
        var px = data.DetachPixelData();
        int w = (int)decoder.PixelWidth, h = (int)decoder.PixelHeight;
        var dark = new bool[w, h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                int lum = (px[i] * 114 + px[i + 1] * 587 + px[i + 2] * 299) / 1000;
                dark[x, y] = lum < threshold;
            }
        return new InkMap(dark, pageW, pageH);
    }
}
