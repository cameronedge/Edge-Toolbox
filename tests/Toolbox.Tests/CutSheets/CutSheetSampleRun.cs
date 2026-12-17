using System.Net;
using Toolbox.Core;
using Toolbox.Documents.Ocr;
using Toolbox.Documents.Pdf;
using Toolbox.Tools;
using Toolbox.Tools.CutSheets;

namespace Toolbox.Tests.CutSheets;

/// <summary>
/// Manual sample run (set TBX_W2_SAMPLE=1): builds a real cut sheet set from fixture PDFs served as
/// "downloads" into C:\dev\Toolbox-fixtures\_out\w2p1\ and renders page 1 of each sheet to PNG for a visual
/// check. Reads the old skill library read-only; writes only under _out\w2p1.
/// </summary>
public sealed class CutSheetSampleRun
{
    private const string OldLib = @"H:\My Drive\Claude\Cut Sheet Finder\Database";
    private const string Out = @"C:\dev\Toolbox-fixtures\_out\w2p1";

    [Fact]
    public async Task BuildSampleSet()
    {
        if (Environment.GetEnvironmentVariable("TBX_W2_SAMPLE") != "1" || !Directory.Exists(OldLib)) return;
        if (Directory.Exists(Out)) Directory.Delete(Out, true);
        var lib = Path.Combine(Out, "lib");
        Directory.CreateDirectory(Path.Combine(lib, "Logo"));
        var logo = Path.Combine(Path.GetDirectoryName(OldLib)!, "Logo", "company-logo.png");
        if (File.Exists(logo)) File.Copy(logo, Path.Combine(lib, "Logo", "company-logo.png"));
        var projRoot = Path.Combine(Out, "project", "WACC Sample");
        Directory.CreateDirectory(Path.Combine(projRoot, "Drafting"));

        var http = new FakeHttp();
        foreach (var (url, file) in new[]
        {
            ("https://images.homedepot-static.com/catalog/pdfImages/kv-8450fm.pdf", "KV-8450FM.pdf"),
            ("https://cdn.shopify.com/s/files/1/0951/0596/files/Install953-961_1.pdf", "OLY-CASCADE-953-961.pdf"),
            ("https://eagle-aluminum.com/wp-content/uploads/Eagle-Ceiling-Clip-Submittal.pdf", "EAGLE-ZCP-600.pdf"),
        })
            http.Routes[url] = (HttpStatusCode.OK, File.ReadAllBytes(Path.Combine(OldLib, "PDFs", "Hardware", file)));

        var claude = new FakeClaude
        {
            Answer = req =>
            {
                var t = ((Toolbox.Claude.TextPart)req.Parts[0]).Text;
                if (req.PromptId == CutSheetPrompts.AiSpecId) return FakeClaude.AiSpecJson;
                return t.Contains("8450FM") ? FakeClaude.Candidates("https://images.homedepot-static.com/catalog/pdfImages/kv-8450fm.pdf")
                     : t.Contains("961") ? FakeClaude.Candidates("https://cdn.shopify.com/s/files/1/0951/0596/files/Install953-961_1.pdf")
                     : t.Contains("ZCP-600") ? FakeClaude.Candidates("https://eagle-aluminum.com/wp-content/uploads/Eagle-Ceiling-Clip-Submittal.pdf")
                     : FakeClaude.Candidates();
            },
        };
        var pdf = new PdfService();
        var ocr = WindowsOcrService.IsAvailable ? new WindowsOcrService() : null;
        var builder = new CutSheetBuilder(claude, pdf, ocr, CutSheetDownloader.CreateHttpClient(http),
            new CutSheetBuilderOptions { LibraryRoot = () => lib });
        var host = new FakeHost
        {
            OnReview = t =>
            {
                // the skill's worked-out box for the 961 row (OCR can't read the table)
                t[0].Rows.Single(r => r["Tag"] == "HW-12")["Highlight"] = "p1:0.068,0.440,0.300,0.024";
                return new ReviewResult(true, t);
            },
        };
        var log = new FakeRunScope();
        var ctx = new ToolRunContext
        {
            Project = new ProjectContext(projRoot), Inputs = new Dictionary<string, string>(), Host = host, Log = log,
            Writer = new SafeFileWriter(), WorkFolder = Path.Combine(Out, "work"),
        };
        CutSheetItem[] items =
        [
            new("HW-04", "Hardware", "100LB Side-Mount Soft-Close Drawer Slide", "Knape & Vogt", "8450FM", "Anochrome", "HW-04 Drawer Slide"),
            new("HW-12", "Hardware", "Disc Tumbler Cam Lock", "Olympus Lock", "961", "US26D", "HW-12 Cam Lock"),
            new("HW-20", "Hardware", "Ceiling Locking Z-Clip", "Eagle Aluminum", "ZCP-600", "Mill", "HW-20 Z-Clip"),
            new("MTL-1", "Material", "Blackened Steel", "Edge Construction Specialties", "", "Satin", "MTL-1 Blackened Steel"),
        ];
        var res = await builder.BuildAsync(ctx, items, "WACC Sample");

        var png = Directory.CreateDirectory(Path.Combine(Out, "png")).FullName;
        var report = new List<string>
        {
            $"library {res.FromLibrary.Count}, downloaded {res.Downloaded.Count}, AI GEN {res.AiGenerated.Count}, skipped {res.Skipped.Count}",
        };
        report.AddRange(res.Skipped.Select(s => "skipped " + s));
        report.AddRange(log.Warnings.Select(w => "warning " + w));
        foreach (var o in res.Outputs.Where(o => o.TargetPath.EndsWith(".pdf") && o.TargetPath.Contains("Drafting")))
        {
            using var d = pdf.Open(o.TargetPath);
            report.Add($"{d.PageCount} pg  {o.TargetPath}");
            await File.WriteAllBytesAsync(Path.Combine(png, Path.GetFileNameWithoutExtension(o.TargetPath) + ".p1.png"), await d.RenderPngAsync(0, 1275));
        }
        File.WriteAllLines(Path.Combine(Out, "report.txt"), report);
        Assert.Equal(3, res.Downloaded.Count);
        Assert.Single(res.AiGenerated);
    }
}
