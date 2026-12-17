// P0 live spike: "Claude reads a WACC finish-schedule tile set into schema JSON and it matches
// the existing WACC entry DWGs". Renders tiles with Windows.Data.Pdf (no W3 renderer yet),
// always saves them, and calls Claude only when ANTHROPIC_API_KEY is set.
//
// Usage: ClaudeSpike [--pdf <takeoff.pdf>] [--assets <_Assets folder>] [--out <dir>] [--list]
//        [--sheet <page>:<name>:<x>,<y>,<w>,<h>]...   (region as fractions of the page, 0..1)
// Defaults are the WACC fixture: page 45 = A701 COMMON AREA FINISH SCHEDULE (table),
// page 44 = A700 COMMON AREA ACCESSORIES SCHEDULE (cabinet hardware AHD-xx). Pages were found
// by reading 1800 px renders of the 45-page takeoff PDF (pages 1-5 are letter-size takeoff pages,
// 6-45 are 5701 x 3456 pt drawing sheets).
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Toolbox.Claude;
using Toolbox.Tools.Materials;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

const int HiResWidth = 10800;   // same scale the skill uses for schedule scrubbing
const int TileW = 1680, TileH = 1000, Overlap = 80;

string pdf = @"C:\dev\Toolbox-fixtures\WACC\Drafting\0 Architecturals\PDFs\WACC_Amenity_Millwork_Takeoff_12-08-2026.pdf";
string assets = @"C:\dev\Toolbox-fixtures\WACC\Drafting\1 Shop CAD Files\_Assets";
string outDir = @"C:\dev\Toolbox-fixtures\_out\w4";
bool listOnly = false;
var sheets = new List<SheetRegion>();
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--pdf": pdf = args[++i]; break;
        case "--assets": assets = args[++i]; break;
        case "--out": outDir = args[++i]; break;
        case "--list": listOnly = true; break;
        case "--sheet": sheets.Add(SheetRegion.Parse(args[++i])); break;
        default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
    }
}
if (sheets.Count == 0)
{
    sheets.Add(new SheetRegion(45, "A701", 0.050, 0.033, 0.537, 0.745));
    sheets.Add(new SheetRegion(44, "A700", 0.322, 0.312, 0.388, 0.262));
}
if (outDir.StartsWith(@"C:\dev\Toolbox-fixtures\", StringComparison.OrdinalIgnoreCase) &&
    !outDir.StartsWith(@"C:\dev\Toolbox-fixtures\_out\", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("refusing to write inside the read-only fixtures; use a folder under _out");
    return 2;
}

var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(pdf));
var doc = await PdfDocument.LoadFromFileAsync(file);
Console.WriteLine($"pdf: {Path.GetFileName(pdf)}  pages: {doc.PageCount}");
if (listOnly)
{
    for (uint p = 0; p < doc.PageCount; p++)
    {
        using var page = doc.GetPage(p);
        Console.WriteLine($"  {p + 1}: {page.Size.Width:0} x {page.Size.Height:0}");
    }
    return 0;
}

var tileDir = Path.Combine(outDir, "tiles");
Directory.CreateDirectory(tileDir);
var tileSets = new Dictionary<string, List<(byte[] Png, string Label)>>();
foreach (var s in sheets)
{
    using var page = doc.GetPage((uint)(s.Page - 1));
    double pw = page.Size.Width, ph = page.Size.Height;
    double scale = HiResWidth / pw; // px per page unit at the hi-res equivalent
    double rx = s.X * pw, ry = s.Y * ph, rw = s.W * pw, rh = s.H * ph;
    double stepX = (TileW - Overlap) / scale, stepY = (TileH - Overlap) / scale;
    double tw = TileW / scale, th = TileH / scale;
    var tiles = new List<(byte[], string)>();
    int r = 0;
    for (double ty = ry; ty < ry + rh; ty += stepY, r++)
    {
        int c = 0;
        for (double tx = rx; tx < rx + rw; tx += stepX, c++)
        {
            double w = Math.Min(tw, pw - tx), h = Math.Min(th, ph - ty);
            if (w <= 0 || h <= 0) continue;
            var png = await RenderRegion(page, tx, ty, w, h, (uint)Math.Round(w * scale));
            var label = $"sheet {s.Name} tile r{r} c{c}";
            var path = Path.Combine(tileDir, $"{s.Name}_r{r}_c{c}.png");
            await File.WriteAllBytesAsync(path, png);
            tiles.Add((png, label));
            if (tx + tw >= rx + rw) break;
        }
        if (ty + th >= ry + rh) break;
    }
    tileSets[s.Name] = tiles;
    Console.WriteLine($"page {s.Page} = {s.Name}: {tiles.Count} tiles ({TileW}x{TileH} at {HiResWidth} px/page width) -> {tileDir}");
}

// Expected marks: the approved WACC entry DWGs. Edge typicals (MEL/MDF/PLY/BB/HW) and Edge-defined
// cabinet tags (CAB-xx) are not on the arch schedules, so they are left out of the comparison.
var expected = ExpectedMarks(assets);
Console.WriteLine($"expected arch marks from _Assets ({expected.Count}): {string.Join(", ", expected)}");

var key = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
if (string.IsNullOrWhiteSpace(key))
{
    Console.WriteLine("skipped: no ANTHROPIC_API_KEY");
    return 0;
}

using var client = new ClaudeClient(() => key);
client.Events = e => { if (e.Kind != "usage") Console.WriteLine($"  [{e.Kind}] {e.Detail}"); };
var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
decimal cost = 0;
foreach (var (name, tiles) in tileSets)
{
    var req = MaterialsPrompts.ExtractFinishSchedule(tiles, name);
    Console.WriteLine($"asking Claude ({req.Tier}) for {name}...");
    var res = await client.AskAsync(req);
    cost += res.Usage.CostUsd;
    await File.WriteAllTextAsync(Path.Combine(outDir, $"spike-{name}.json"), res.Json);
    var ex = MaterialsPrompts.ParseExtraction(res.Json);
    Console.WriteLine($"  {name}: {ex.Rows.Count} rows, model {res.Usage.Model}, in {res.Usage.InputTokens} out {res.Usage.OutputTokens} tokens, ${res.Usage.CostUsd:0.0000}");
    foreach (var row in ex.Rows) found.Add(row.Mark.Trim());
    foreach (var n in ex.ReviewerNotes) Console.WriteLine($"  note: {n}");
}
var missing = expected.Where(m => !found.Contains(m)).ToList();
Console.WriteLine($"expected marks found: {expected.Count - missing.Count}/{expected.Count}");
if (missing.Count > 0) Console.WriteLine($"missing: {string.Join(", ", missing)}");
Console.WriteLine($"extra marks read (not in _Assets; usually out of scope): {found.Count(f => !expected.Contains(f))}");
Console.WriteLine($"total cost: ${cost:0.0000}");
return missing.Count == 0 ? 0 : 1;

static async Task<byte[]> RenderRegion(PdfPage page, double x, double y, double w, double h, uint destWidth)
{
    using var stream = new InMemoryRandomAccessStream();
    var opts = new PdfPageRenderOptions
    {
        SourceRect = new Windows.Foundation.Rect(x, y, w, h),
        DestinationWidth = destWidth,
        BitmapEncoderId = Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
    };
    await page.RenderToStreamAsync(stream, opts);
    using var s = stream.AsStreamForRead();
    using var ms = new MemoryStream();
    await s.CopyToAsync(ms);
    return ms.ToArray();
}

static SortedSet<string> ExpectedMarks(string assets)
{
    var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
    var skip = new Regex(@"^(MEL|MDF|PLY|BB|HW|CAB)-", RegexOptions.IgnoreCase);
    foreach (var sub in new[] { "Finishes", "Hardware" })
    {
        var dir = Path.Combine(assets, sub);
        if (!Directory.Exists(dir)) continue;
        foreach (var f in Directory.GetFiles(dir, "*.dwg"))
        {
            var name = Path.GetFileNameWithoutExtension(f);
            if (name.StartsWith('_')) continue;
            var tag = name.Split(' ')[0];
            if (!skip.IsMatch(tag)) set.Add(tag);
        }
    }
    return set;
}

internal sealed record SheetRegion(int Page, string Name, double X, double Y, double W, double H)
{
    public static SheetRegion Parse(string s)
    {
        var parts = s.Split(':');
        var n = parts[2].Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        return new SheetRegion(int.Parse(parts[0]), parts[1], n[0], n[1], n[2], n[3]);
    }
}
