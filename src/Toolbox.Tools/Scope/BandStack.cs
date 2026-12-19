using System.Runtime.InteropServices.WindowsRuntime;
using Toolbox.Documents;
using Toolbox.Tools.Materials;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Toolbox.Tools.Scope;

/// <summary>
/// Row bands of a schedule stacked into one strip before tiling: the header on top, then each in-scope band, with a
/// grey separator line between them. Bands share the schedule's width, so stacking them gives the same tiles as the
/// whole schedule would, only shorter: never more tiles than the unscoped read. Tiles are the usual
/// <see cref="ScheduleTiler.TileW"/> x <see cref="ScheduleTiler.TileH"/> with <see cref="ScheduleTiler.Overlap"/>.
/// </summary>
public static class BandStack
{
    /// <summary>Pixels of grey between two stacked bands.</summary>
    public const int GapPx = 14;

    /// <summary>Whether the areas are full-width bands of one schedule (same left edge and width), so they stack.</summary>
    public static bool Stackable(IReadOnlyList<RectPt> areas) =>
        areas.Count > 1 && areas.All(a => Math.Abs(a.X - areas[0].X) < 0.5 && Math.Abs(a.W - areas[0].W) < 0.5);

    /// <summary>The plan: px-per-point scale, each band's height in px, and the tiles (px) of the stacked strip.</summary>
    public static (double Scale, IReadOnlyList<int> BandPx, IReadOnlyList<(int X, int Y, int W, int H, int Row, int Col)> Tiles) Plan(
        IPdfDocument doc, int page, IReadOnlyList<RectPt> areas)
    {
        var (pw, _) = doc.PageSize(page);
        double scale = ScheduleTiler.HiResWidth / pw;
        while (true)
        {
            var heights = areas.Select(a => Math.Max(1, (int)Math.Round(a.H * scale))).ToList();
            int width = Math.Max(1, (int)Math.Round(areas[0].W * scale));
            int height = heights.Sum() + GapPx * (areas.Count - 1);
            var tiles = Tiles(width, height);
            if (tiles.Count <= ScheduleTiler.MaxTiles || scale <= 1.0) return (scale, heights, tiles);
            scale *= 0.85;
        }
    }

    /// <summary>The tile grid of a strip in pixels, the same grid <see cref="ScheduleTiler.Layout"/> uses in points.</summary>
    public static IReadOnlyList<(int X, int Y, int W, int H, int Row, int Col)> Tiles(int width, int height)
    {
        int stepX = ScheduleTiler.TileW - ScheduleTiler.Overlap, stepY = ScheduleTiler.TileH - ScheduleTiler.Overlap;
        var list = new List<(int, int, int, int, int, int)>();
        for (int y = 0, r = 0; ; y += stepY, r++)
        {
            for (int x = 0, c = 0; ; x += stepX, c++)
            {
                int w = Math.Min(ScheduleTiler.TileW, width - x), h = Math.Min(ScheduleTiler.TileH, height - y);
                if (w > 1 && h > 1) list.Add((x, y, w, h, r, c));
                if (x + ScheduleTiler.TileW >= width) break;
            }
            if (y + ScheduleTiler.TileH >= height) break;
        }
        return list;
    }

    public static IReadOnlyList<(int W, int H)> PixelSizes(IPdfDocument doc, int page, IReadOnlyList<RectPt> areas) =>
        Plan(doc, page, areas).Tiles.Select(t => (t.W, t.H)).ToList();

    /// <summary>
    /// Renders the stacked strip one tile column at a time (each band rendered for that column's width, stacked with
    /// grey gaps) and cuts it into tiles labelled "sheet X bands tile rR cC".
    /// </summary>
    public static async Task<IReadOnlyList<(byte[] Png, string Label)>> RenderAsync(IPdfDocument doc, int page, string sheetName,
        IReadOnlyList<RectPt> areas, CancellationToken ct = default)
    {
        var (scale, _, plan) = Plan(doc, page, areas);
        var result = new List<(byte[] Png, string Label, int Row, int Col)>();
        foreach (var col in plan.GroupBy(t => t.Col).OrderBy(g => g.Key))
        {
            ct.ThrowIfCancellationRequested();
            var first = col.First();
            int colW = first.W;
            double x0 = areas[0].X + first.X / scale, wPt = colW / scale;
            // the column of the strip: each band rendered at this width, a grey gap between bands
            var pieces = new List<(byte[] Px, int W, int H)>();
            foreach (var a in areas)
            {
                var png = await doc.RenderPngAsync(page, colW, new RectPt(x0, a.Y, wPt, a.H), ct).ConfigureAwait(false);
                pieces.Add(await DecodeAsync(png, ct).ConfigureAwait(false));
            }
            int height = pieces.Sum(p => p.H) + GapPx * (pieces.Count - 1);
            var strip = new byte[colW * height * 4];
            Array.Fill(strip, (byte)255);
            int y = 0;
            for (int i = 0; i < pieces.Count; i++)
            {
                if (i > 0)
                {
                    for (int g = 0; g < GapPx; g++) FillRow(strip, colW, y + g, g is > 3 and < GapPx - 4 ? (byte)150 : (byte)255);
                    y += GapPx;
                }
                var (px, w, h) = pieces[i];
                for (int r = 0; r < h; r++)
                    System.Buffer.BlockCopy(px, r * w * 4, strip, (y + r) * colW * 4, Math.Min(w, colW) * 4);
                y += h;
            }
            // cut the strip into tiles with the usual overlap
            int stepY = ScheduleTiler.TileH - ScheduleTiler.Overlap;
            for (int ty = 0, row = 0; ; ty += stepY, row++)
            {
                int th = Math.Min(ScheduleTiler.TileH, height - ty);
                if (th > 1)
                {
                    var tile = new byte[colW * th * 4];
                    System.Buffer.BlockCopy(strip, ty * colW * 4, tile, 0, tile.Length);
                    result.Add((await EncodeAsync(tile, colW, th, ct).ConfigureAwait(false), $"sheet {sheetName} bands tile r{row} c{col.Key}", row, col.Key));
                }
                if (ty + ScheduleTiler.TileH >= height) break;
            }
        }
        return result.OrderBy(t => t.Row).ThenBy(t => t.Col).Select(t => (t.Png, t.Label)).ToList();
    }

    private static void FillRow(byte[] px, int w, int y, byte v)
    {
        int o = y * w * 4;
        for (int x = 0; x < w; x++) { px[o + x * 4] = v; px[o + x * 4 + 1] = v; px[o + x * 4 + 2] = v; px[o + x * 4 + 3] = 255; }
    }

    private static async Task<(byte[] Px, int W, int H)> DecodeAsync(byte[] png, CancellationToken ct)
    {
        using var ms = new InMemoryRandomAccessStream();
        await ms.WriteAsync(png.AsBuffer()).AsTask(ct).ConfigureAwait(false);
        ms.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(ms).AsTask(ct).ConfigureAwait(false);
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct).ConfigureAwait(false);
        return (data.DetachPixelData(), (int)decoder.PixelWidth, (int)decoder.PixelHeight);
    }

    private static async Task<byte[]> EncodeAsync(byte[] bgra, int w, int h, CancellationToken ct)
    {
        using var dest = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, dest).AsTask(ct).ConfigureAwait(false);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)w, (uint)h, 96, 96, bgra);
        await encoder.FlushAsync().AsTask(ct).ConfigureAwait(false);
        var bytes = new byte[dest.Size];
        using var reader = new DataReader(dest.GetInputStreamAt(0));
        await reader.LoadAsync((uint)dest.Size).AsTask(ct).ConfigureAwait(false);
        reader.ReadBytes(bytes);
        return bytes;
    }
}
