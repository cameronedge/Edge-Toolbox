using System.Diagnostics;
using System.Text;
using PdfSharp.Pdf;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Documents.Pdf;
using Toolbox.Tests.WoPackages;
using Toolbox.Tools;
using Toolbox.Tools.Hyperlinker;
using Xunit.Abstractions;
using static Toolbox.Tests.Pdf.TestPdf;

namespace Toolbox.Tests.Hyperlinker;

/// <summary>
/// Acceptance run on COPIES of the Golden Hotel shop and arch sets (fixtures are read-only). Outputs, the report and
/// check images go to C:\dev\Toolbox-fixtures\_out\w3live. It copies and reads large PDFs, so it runs only when
/// TOOLBOX_FIXTURE_RUNS=1 (and the fixtures exist); otherwise it passes trivially.
/// </summary>
[Trait("Category", "Slow")]
public class HyperlinkerFixtureRuns(ITestOutputHelper output)
{
    private const string Out = @"C:\dev\Toolbox-fixtures\_out\w3live";
    private const string GhArch = @"C:\dev\Toolbox-fixtures\GoldenHotel\Drafting\0 Architecturals\PDFs\05_The Golden Hotel - Guestrooms Drawings (90_ CDs).pdf";
    private const string GhShop = @"C:\dev\Toolbox-fixtures\GoldenHotel\Drafting\2 Shop PDF Files\Archive\Golden Hotel Units (U).pdf";

    private static bool Enabled(params string[] files) =>
        Environment.GetEnvironmentVariable("TOOLBOX_FIXTURE_RUNS") == "1" && files.All(File.Exists);

    private static string CopyTo(string folder, string file)
    {
        Directory.CreateDirectory(folder);
        var dest = Path.Combine(folder, Path.GetFileName(file));
        File.Copy(file, dest, overwrite: true);
        return dest;
    }

    private static string Stats(FakeHost host)
    {
        var rows = host.Reviewed[0].Rows;
        int Sum(string c) => rows.Sum(r => int.Parse(r[c]));
        var sb = new StringBuilder();
        sb.AppendLine($"Shop sheets with refs: {rows.Count}; refs {Sum("Refs found")}, precise {Sum("Linked precise")}, whole sheet {Sum("Linked whole sheet")}, unresolved {Sum("Unresolved")}");
        sb.AppendLine();
        sb.AppendLine(string.Join("\t", DrawingHyperlinkerTool.ReviewColumns));
        foreach (var r in rows) sb.AppendLine(string.Join("\t", DrawingHyperlinkerTool.ReviewColumns.Select(c => r.GetValueOrDefault(c, ""))));
        return sb.ToString();
    }

    /// <summary>All links written into a file: page, rect, action, tooltip.</summary>
    private static List<(int Page, double[] Rect, PdfDictionary Action, string Tip)> ReadLinks(string path)
    {
        var list = new List<(int, double[], PdfDictionary, string)>();
        using var pdf = OpenRead(path);
        for (int p = 0; p < pdf.PageCount; p++)
            foreach (var a in Annots(pdf, p).Where(a => a.Elements.GetName("/Subtype") == "/Link" && a.Elements.ContainsKey(PdfLinkWriter.MarkerKey)))
                if (a.Elements.GetDictionary("/A") is { } act) list.Add((p, Numbers(a.Elements.GetArray("/Rect")!), act, a.Elements.GetString("/Contents")));
        return list;
    }

    /// <summary>Renders the source box (with context) and the FitR target of cross-file links, one per distinct target.</summary>
    private static async Task<List<string>> SpotChecks(string prefix, string source, int count)
    {
        var dir = Path.Combine(Out, "checks");
        Directory.CreateDirectory(dir);
        var picks = ReadLinks(source).Where(x => x.Action.Elements.GetName("/S") == "/GoToR")
            .GroupBy(x => x.Tip).Select(g => g.First())
            // One per target sheet first (sheet = the text before " - " in "Arch: 2/A09.02 - TITLE"), then the rest.
            .GroupBy(x => x.Tip.Split(" - ")[0].Split('/')[^1])
            .SelectMany(g => g.Select((x, i) => (x, i)))
            .OrderBy(t => t.i).ThenBy(t => t.x.Page).Select(t => t.x).Take(count).OrderBy(x => x.Page).ToList();
        using var src = new PdfFileDocument(source);
        var lines = new List<string>();
        int n = 0;
        foreach (var (page, rect, act, tip) in picks)
        {
            var nums = Numbers(act.Elements.GetArray("/D")!);
            var file = act.Elements.GetDictionary("/F")!.Elements.GetString("/F");
            using var t = new PdfFileDocument(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, file)));
            int tpage = (int)nums[0];
            var area = t.Frame(tpage).FromUser(new UserRect(nums[2], nums[3], nums[4], nums[5]));
            var (tw, th) = t.PageSize(tpage);
            bool whole = area.W > 0.95 * tw && area.H > 0.95 * th;
            n++;
            var box = src.Frame(page).FromUser(new UserRect(rect[0], rect[1], rect[2], rect[3]));
            var (sw, sh) = src.PageSize(page);
            var ctxBox = Clamp(new RectPt(box.X - 220, box.Y - 120, box.W + 440, box.H + 200), sw, sh);
            var name = $"{prefix}-{n:00}";
            File.WriteAllBytes(Path.Combine(dir, name + "-a-source.png"), await src.RenderPngAsync(page, 800, ctxBox));
            File.WriteAllBytes(Path.Combine(dir, name + "-b-target.png"), await t.RenderPngAsync(tpage, 1400, area));
            lines.Add($"{name}: shop p{page + 1} ({src.SheetNumber(page)}) box {box.X:0},{box.Y:0} '{tip}' -> {file} p{tpage + 1} ({t.SheetNumber(tpage)}) " +
                      $"area {area.X:0},{area.Y:0},{area.W:0},{area.H:0}{(whole ? " (whole sheet)" : "")}");
        }
        File.WriteAllLines(Path.Combine(dir, prefix + "-checks.txt"), lines);
        return lines;
    }

    private static RectPt Clamp(RectPt r, double w, double h)
    {
        double x = Math.Max(0, r.X), y = Math.Max(0, r.Y);
        return new RectPt(x, y, Math.Min(w, r.X + r.W) - x, Math.Min(h, r.Y + r.H) - y);
    }

    [Fact]
    public async Task Golden_hotel_linked_shop_copy()
    {
        if (!Enabled(GhArch, GhShop)) return;
        var cache = Path.Combine(Out, "work", "_pdf-index-cache");
        if (Directory.Exists(cache)) Directory.Delete(cache, true);
        var root = Path.Combine(Out, "golden");
        var arch = CopyTo(Path.Combine(root, "0 Architecturals", "PDFs"), GhArch);
        var shop = CopyTo(Path.Combine(root, "2 Shop PDF Files"), GhShop);
        var archStamp = (Sha(arch), File.GetLastWriteTimeUtc(arch));
        var shopStamp = (Sha(shop), File.GetLastWriteTimeUtc(shop));

        var host = new FakeHost("");
        var work = Path.Combine(Out, "work", "golden-run");
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        var ctx = new ToolRunContext
        {
            Project = new ProjectContext(root),
            Inputs = new Dictionary<string, string> { [DrawingHyperlinkerTool.InputShop] = shop, [DrawingHyperlinkerTool.InputArch] = arch },
            Host = host, Log = new FakeScope(), Writer = new SafeFileWriter(), WorkFolder = work,
        };
        var sw = Stopwatch.StartNew();
        var outcome = await new DrawingHyperlinkerTool().RunAsync(ctx);
        var time = sw.Elapsed;
        Assert.True(outcome.Ok, outcome.Summary);
        Assert.Equal(archStamp, (Sha(arch), File.GetLastWriteTimeUtc(arch)));
        Assert.Equal(shopStamp, (Sha(shop), File.GetLastWriteTimeUtc(shop)));

        var linked = outcome.Outputs[0].TargetPath;
        var all = ReadLinks(linked);
        var cross = all.Where(x => x.Action.Elements.GetName("/S") == "/GoToR").ToList();
        int crossWhole = cross.Count(x => !x.Tip.Contains(" - ", StringComparison.Ordinal)); // precise tooltips name the view: "Arch: 2/A09.02 - TITLE"
        var byTarget = string.Join("\n", cross.GroupBy(x => x.Tip).OrderBy(g => g.Key).Select(g => $"  {g.Count(),3} x {g.Key}"));
        var checks = await SpotChecks("golden", linked, 9);
        var text = $"{outcome.Summary}\nWall time {time.TotalSeconds:0.0} s\n\n" +
                   $"Shop -> arch links: {cross.Count}; precise {cross.Count - crossWhole}, whole sheet {crossWhole}\n{byTarget}\n" +
                   $"Shop -> shop links: {all.Count - cross.Count}\n\n{Stats(host)}\nSpot checks (shop -> arch):\n{string.Join("\n", checks)}\n";
        Directory.CreateDirectory(Out);
        File.WriteAllText(Path.Combine(Out, "golden-linked-report.txt"), text);
        output.WriteLine(text);
    }
}
