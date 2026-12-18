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
/// Acceptance runs on COPIES of the fixture sets (fixtures are read-only). Outputs, reports and check images go to
/// C:\dev\Toolbox-fixtures\_out\w3p2. They copy and rewrite large PDFs, so they run only when TOOLBOX_FIXTURE_RUNS=1
/// (and the fixtures exist); otherwise they pass trivially.
/// </summary>
[Trait("Category", "Slow")]
public class HyperlinkerFixtureRuns(ITestOutputHelper output)
{
    private const string Out = @"C:\dev\Toolbox-fixtures\_out\w3p2";
    private const string GhArch = @"C:\dev\Toolbox-fixtures\GoldenHotel\Drafting\0 Architecturals\PDFs\05_The Golden Hotel - Guestrooms Drawings (90_ CDs).pdf";
    private const string GhShop = @"C:\dev\Toolbox-fixtures\GoldenHotel\Drafting\2 Shop PDF Files\Archive\Golden Hotel Units (U).pdf";
    private const string WaccArch = @"C:\dev\Toolbox-fixtures\WACC\Drafting\0 Architecturals\PDFs\WACC ASI #2 ,_01 Construction Plans\WACC - Arch - ASI 002.pdf";

    private static bool Enabled(params string[] files) =>
        Environment.GetEnvironmentVariable("TOOLBOX_FIXTURE_RUNS") == "1" && files.All(File.Exists);

    private static void ColdCache()
    {
        var cache = Path.Combine(Out, "work", "_pdf-index-cache");
        if (Directory.Exists(cache)) Directory.Delete(cache, true);
    }

    private static string CopyTo(string folder, string file)
    {
        Directory.CreateDirectory(folder);
        var dest = Path.Combine(folder, Path.GetFileName(file));
        File.Copy(file, dest, overwrite: true);
        return dest;
    }

    private async Task<(ToolOutcome Outcome, FakeHost Host, TimeSpan Time)> Run(string name, string answer, string arch, string? shop)
    {
        var host = new FakeHost(answer);
        var work = Path.Combine(Out, "work", $"{name}-run");
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        var inputs = new Dictionary<string, string> { [DrawingHyperlinkerTool.InputArch] = arch };
        if (shop is not null) inputs[DrawingHyperlinkerTool.InputShop] = shop;
        var ctx = new ToolRunContext
        {
            Project = new ProjectContext(Path.Combine(Out, name)),
            Inputs = inputs, Host = host, Log = new FakeScope(), Writer = new SafeFileWriter(), WorkFolder = work,
        };
        var sw = Stopwatch.StartNew();
        var outcome = await new DrawingHyperlinkerTool().RunAsync(ctx);
        return (outcome, host, sw.Elapsed);
    }

    private static string Stats(FakeHost host)
    {
        var rows = host.Reviewed[0].Rows;
        int Sum(string c) => rows.Sum(r => int.Parse(r[c]));
        var sb = new StringBuilder();
        foreach (var g in rows.GroupBy(r => r["File"]))
        {
            int S(string c) => g.Sum(r => int.Parse(r[c]));
            sb.AppendLine($"{g.Key}: {g.Count()} sheets with refs; refs found {S("Refs found")}; links: precise {S("Linked precise")}, " +
                          $"whole-sheet fallback {S("Linked whole sheet")}, sheet callouts {S("Sheet callouts")}, cross-links {S("Cross-links")}; unresolved {S("Unresolved")}");
        }
        sb.AppendLine($"Total: refs {Sum("Refs found")}, precise {Sum("Linked precise")}, whole sheet {Sum("Linked whole sheet")}, sheet callouts {Sum("Sheet callouts")}, cross {Sum("Cross-links")}, unresolved {Sum("Unresolved")}");
        sb.AppendLine();
        sb.AppendLine(string.Join("\t", DrawingHyperlinkerTool.ReviewColumns));
        foreach (var r in rows) sb.AppendLine(string.Join("\t", DrawingHyperlinkerTool.ReviewColumns.Select(c => r.GetValueOrDefault(c, ""))));
        return sb.ToString();
    }

    /// <summary>Renders the source box (with context) and the FitR target of written links, for a person to look at.</summary>
    private static async Task<List<string>> SpotChecks(string prefix, string source, int count, int seed)
    {
        var dir = Path.Combine(Out, "checks");
        Directory.CreateDirectory(dir);
        var picks = new List<(int Page, double[] Rect, PdfDictionary Action, string Tip)>();
        using (var pdf = OpenRead(source))
        {
            for (int p = 0; p < pdf.PageCount; p++)
                foreach (var a in Annots(pdf, p).Where(a => a.Elements.GetName("/Subtype") == "/Link" && a.Elements.ContainsKey(PdfLinkWriter.MarkerKey)))
                {
                    var act = a.Elements.GetDictionary("/A");
                    if (act is null) continue;
                    picks.Add((p, Numbers(a.Elements.GetArray("/Rect")!), act, a.Elements.GetString("/Contents")));
                }
        }
        // Precise links only (the target is not the whole page), spread over the set.
        var rnd = new Random(seed);
        using var src = new PdfFileDocument(source);
        var lines = new List<string>();
        var chosen = picks.Where(x => !x.Tip.StartsWith("Sheet ")).OrderBy(_ => rnd.Next()).ToList();
        int n = 0;
        foreach (var (page, rect, act, tip) in chosen)
        {
            if (n >= count) break;
            var d = act.Elements.GetArray("/D")!;
            var nums = Numbers(d);
            string? file = act.Elements.GetName("/S") == "/GoToR" ? act.Elements.GetDictionary("/F")!.Elements.GetString("/F") : null;
            var targetPath = file is null ? source : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, file));
            using var tdoc = file is null ? null : new PdfFileDocument(targetPath);
            var t = tdoc ?? src;
            int tpage = file is null ? PageIndexOf(source, d) : (int)nums[0];
            var tf = t.Frame(tpage);
            var area = tf.FromUser(new UserRect(nums[2], nums[3], nums[4], nums[5]));
            var (tw, th) = t.PageSize(tpage);
            if (area.W > 0.95 * tw && area.H > 0.95 * th) continue; // whole sheet
            n++;
            var sf = src.Frame(page);
            var box = sf.FromUser(new UserRect(rect[0], rect[1], rect[2], rect[3]));
            var (sw, sh) = src.PageSize(page);
            var ctxBox = Clamp(new RectPt(box.X - 160, box.Y - 110, box.W + 320, box.H + 220), sw, sh);
            var name = $"{prefix}-{n:00}";
            File.WriteAllBytes(Path.Combine(dir, name + "-a-source.png"), await src.RenderPngAsync(page, 700, ctxBox));
            File.WriteAllBytes(Path.Combine(dir, name + "-b-target.png"), await t.RenderPngAsync(tpage, 1400, area));
            lines.Add($"{name}: source p{page + 1} ({src.SheetNumber(page)}) box {box.X:0},{box.Y:0} '{tip}' -> {(file ?? "same file")} p{tpage + 1} ({t.SheetNumber(tpage)}) area {area.X:0},{area.Y:0},{area.W:0},{area.H:0}");
        }
        File.WriteAllLines(Path.Combine(dir, prefix + "-checks.txt"), lines);
        return lines;
    }

    private static int PageIndexOf(string path, PdfArray dest)
    {
        using var pdf = OpenRead(path);
        var r = dest.Elements[0] as PdfSharp.Pdf.Advanced.PdfReference;
        for (int i = 0; i < pdf.PageCount; i++)
            if (pdf.Pages[i].Reference?.ObjectID == r?.ObjectID) return i;
        return 0;
    }

    private static RectPt Clamp(RectPt r, double w, double h)
    {
        double x = Math.Max(0, r.X), y = Math.Max(0, r.Y);
        return new RectPt(x, y, Math.Min(w, r.X + r.W) - x, Math.Min(h, r.Y + r.H) - y);
    }

    private void Report(string file, string text)
    {
        Directory.CreateDirectory(Out);
        File.WriteAllText(Path.Combine(Out, file), text);
        output.WriteLine(text);
    }

    [Fact]
    public async Task Golden_hotel_arch_set()
    {
        if (!Enabled(GhArch)) return;
        ColdCache();
        var arch = CopyTo(Path.Combine(Out, "golden-arch"), GhArch);
        var (outcome, host, time) = await Run("golden-arch", DrawingHyperlinkerTool.AnswerArch, arch, null);
        Assert.True(outcome.Ok, outcome.Summary);
        var checks = await SpotChecks("golden", arch, 10, 11);
        Report("golden-arch-report.txt", $"{outcome.Summary}\nWall time {time.TotalSeconds:0.0} s\n\n{Stats(host)}\nSpot checks:\n{string.Join("\n", checks)}\n");
    }

    [Fact]
    public async Task Wacc_asi002_arch_set_with_timing()
    {
        if (!Enabled(WaccArch)) return;
        ColdCache();
        var arch = CopyTo(Path.Combine(Out, "wacc-arch"), WaccArch);
        var (outcome, host, time) = await Run("wacc-arch", DrawingHyperlinkerTool.AnswerArch, arch, null);
        Assert.True(outcome.Ok, outcome.Summary);
        var checks = await SpotChecks("wacc", arch, 6, 5);
        // Second run on the (now linked) copy: reads from a fresh index, replaces the earlier links.
        var (again, _, time2) = await Run("wacc-arch", DrawingHyperlinkerTool.AnswerArch, arch, null);
        Assert.True(again.Ok, again.Summary);
        // Third run: the index of the linked file is cached now.
        var (third, _, time3) = await Run("wacc-arch", DrawingHyperlinkerTool.AnswerArch, arch, null);
        Assert.True(third.Ok, third.Summary);
        Report("wacc-arch-report.txt", $"{outcome.Summary}\nWall time {time.TotalSeconds:0.0} s cold; re-run on the linked file {time2.TotalSeconds:0.0} s (cold), again {time3.TotalSeconds:0.0} s (index cache hit)\n\n{Stats(host)}\nSpot checks:\n{string.Join("\n", checks)}\n");
    }

    [Fact]
    public async Task Golden_hotel_both_sets_cross_linked()
    {
        if (!Enabled(GhArch, GhShop)) return;
        var folder = Path.Combine(Out, "golden-both");
        var arch = CopyTo(folder, GhArch);
        var shop = CopyTo(folder, GhShop);
        var (outcome, host, time) = await Run("golden-both", DrawingHyperlinkerTool.AnswerBoth, arch, shop);
        Assert.True(outcome.Ok, outcome.Summary);
        Assert.Contains("cross-links", outcome.Summary);
        var checks = await SpotChecks("both-shop", shop, 4, 3);
        Report("golden-both-report.txt", $"{outcome.Summary}\nWall time {time.TotalSeconds:0.0} s\n\n{Stats(host)}\nSpot checks (shop -> arch):\n{string.Join("\n", checks)}\n");
    }
}
