using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Toolbox.Core;
using Toolbox.Documents;
using Toolbox.Tools;
using Toolbox.Tools.DoorSchedule;
using Toolbox.Tools.Materials;
using Toolbox.Tools.ShopReview;
using Microsoft.Extensions.DependencyInjection;

namespace Toolbox.Tests.Live;

/// <summary>
/// First live Claude runs on fixture COPIES under C:\dev\Toolbox-fixtures\_out\live. Every test is skipped unless
/// TOOLBOX_LIVE=1, so the normal suite never spends money. TOOLBOX_LIVE_RUN=Door (etc.) picks one run.
/// The total spend across all runs is capped at $8 (see <see cref="LiveLedger"/>); gates are saved as JSON under
/// _out\live\&lt;run&gt;\gates and each run writes report.txt + a log.
/// </summary>
[Collection("live")] // never in parallel: one ledger, one budget
public sealed class LiveRunTests
{
    private const string Fixtures = @"C:\dev\Toolbox-fixtures";
    private static string Live => LiveRun.Root;

    // ------------------------------------------------------------------------------------------------
    // 1. Finish & Hardware Package on the WACC copy (CAD if full AutoCAD is present; cut sheets capped at 5).
    // ------------------------------------------------------------------------------------------------
    [LiveFact]
    public async Task Run1_FinishHardwarePackage_Wacc()
    {
        using var run = new LiveRun("wacc-package", runCap: 4.00m);
        var project = new ProjectContext(Path.Combine(Live, "WACC"));
        var inputs = new Dictionary<string, string>
        {
            [FinishHardwarePackageTool.InputPdf] = Path.Combine(project.Root, @"Drafting\0 Architecturals\PDFs\WACC_Amenity_Millwork_Takeoff_12-08-2026.pdf"),
            [FinishHardwarePackageTool.InputNarrative] = Path.Combine(project.Root, @"Drafting\8 Narratives\Waldorf Astoria Narrative.xlsx"),
        };
        var outcome = await run.RunAsync(run.Tool<FinishHardwarePackageTool>(), project, inputs);

        // Reference: the tags the team actually scheduled (entry DWG names in the original fixture).
        var refMat = TagsOf(Path.Combine(Fixtures, @"WACC\Drafting\1 Shop CAD Files\_Assets\Finishes"));
        var refHw = TagsOf(Path.Combine(Fixtures, @"WACC\Drafting\1 Shop CAD Files\_Assets\Hardware"));
        var list = run.Host.Gates.LastOrDefault(g => g.Gate == "Review the materials list").Tables;
        var sb = new StringBuilder();
        sb.AppendLine($"Outcome ok={outcome.Ok}: {outcome.Summary}");
        if (list is not null)
        {
            var mat = list.First(t => t.Title == MaterialsReview.MaterialsTitle).Rows;
            var hw = list.First(t => t.Title == MaterialsReview.HardwareTitle).Rows;
            Compare(sb, "Materials", refMat, mat.Select(r => r.GetValueOrDefault("TAG") ?? "").ToList());
            Compare(sb, "Hardware", refHw, hw.Select(r => r.GetValueOrDefault("TAG") ?? "").ToList());
            sb.AppendLine("Materials rows:");
            foreach (var r in mat) sb.AppendLine($"  {r.GetValueOrDefault("TAG"),-10} {r.GetValueOrDefault("DESC")}");
            sb.AppendLine("Hardware rows:");
            foreach (var r in hw) sb.AppendLine($"  {r.GetValueOrDefault("TAG"),-10} {r.GetValueOrDefault("QTY"),-4} {r.GetValueOrDefault("U/M"),-4} {r.GetValueOrDefault("DESC")}");
        }
        sb.AppendLine("Warnings:");
        foreach (var w in run.Scope.Warnings) sb.AppendLine("  " + w);
        run.Report(sb.ToString());
    }

    // ------------------------------------------------------------------------------------------------
    // 2. Door Schedule on the Golden Hotel arch set vs the known-good golden-hotel.json.
    // ------------------------------------------------------------------------------------------------
    [LiveFact]
    public async Task Run2_DoorSchedule_GoldenHotel()
    {
        using var run = new LiveRun("door-schedule", runCap: 1.75m);
        var project = new ProjectContext(Path.Combine(Live, "GoldenHotel"));
        var inputs = new Dictionary<string, string>
        {
            [DoorScheduleTool.InputPdf] = Path.Combine(project.Root, @"Drafting\0 Architecturals\PDFs\05_The Golden Hotel - Guestrooms Drawings (90_ CDs).pdf"),
        };
        var outcome = await run.RunAsync(run.Tool<DoorScheduleTool>(), project, inputs,
            new Dictionary<string, string> { [DoorScheduleTool.OptionDate] = "12/9/2026" });

        using var golden = JsonDocument.Parse(File.ReadAllText(Path.Combine(Fixtures, @"GoldenHotel\DoorSchedule\golden-hotel.json")));
        var sb = new StringBuilder();
        sb.AppendLine($"Outcome ok={outcome.Ok}: {outcome.Summary}");
        var tables = run.Host.Gates.LastOrDefault(g => g.Gate == "Review the door schedule").Tables;
        if (tables is not null)
        {
            var got = tables.First(t => t.Title == DoorReview.OpeningsTitle).Rows
                .GroupBy(r => Norm(r.GetValueOrDefault("Door"))).ToDictionary(g => g.Key, g => g.First());
            var want = golden.RootElement.GetProperty("doors").EnumerateArray().ToList();
            int found = 0, hand = 0, hw = 0, size = 0;
            var diffs = new List<string>();
            foreach (var d in want)
            {
                var id = Norm(S(d, "door"));
                if (!got.TryGetValue(id, out var r)) { diffs.Add($"MISSING {S(d, "door")}"); continue; }
                found++;
                if (Norm(r.GetValueOrDefault("Handing")) == Norm(S(d, "handing"))) hand++; else diffs.Add($"{id} handing {r.GetValueOrDefault("Handing")} (want {S(d, "handing")})");
                if (Norm(r.GetValueOrDefault("HW Set")).TrimStart('#') == Norm(S(d, "hw")).TrimStart('#')) hw++; else diffs.Add($"{id} hw {r.GetValueOrDefault("HW Set")} (want {S(d, "hw")})");
                if (Norm(r.GetValueOrDefault("Width")) == Norm(S(d, "width")) && Norm(r.GetValueOrDefault("Height")) == Norm(S(d, "height"))) size++;
                else diffs.Add($"{id} size {r.GetValueOrDefault("Width")} x {r.GetValueOrDefault("Height")} (want {S(d, "width")} x {S(d, "height")})");
            }
            var extra = got.Keys.Except(want.Select(d => Norm(S(d, "door")))).ToList();
            sb.AppendLine($"Openings: reference {want.Count}, found {found}, extra {extra.Count} [{string.Join(", ", extra)}]");
            sb.AppendLine($"Handing match {hand}/{found}; HW set match {hw}/{found}; size match {size}/{found}");
            var wantSets = golden.RootElement.GetProperty("sets").EnumerateArray().Select(s => Norm(S(s, "set")).TrimStart('#')).Where(s => s.Length > 0).ToHashSet();
            var gotSets = tables.First(t => t.Title == DoorReview.HardwareTitle).Rows.Select(r => Norm(r.GetValueOrDefault("Set")).TrimStart('#')).Where(s => s.Length > 0).ToHashSet();
            sb.AppendLine($"Hardware sets: reference [{string.Join(",", wantSets.Order())}], got [{string.Join(",", gotSets.Order())}]");
            sb.AppendLine("Differences:");
            foreach (var x in diffs) sb.AppendLine("  " + x);
        }
        sb.AppendLine("Warnings:");
        foreach (var w in run.Scope.Warnings) sb.AppendLine("  " + w);
        run.Report(sb.ToString());
    }

    // ------------------------------------------------------------------------------------------------
    // 3. Shop Drawing Review: Golden Hotel Units (U), 3 sheets with known findings, vs the 2026-12-15 reference redline.
    // ------------------------------------------------------------------------------------------------
    private static readonly string[] ShopSheets = ["U-01A", "U-02A", "U-06F"];

    [LiveFact]
    public async Task Run3_ShopDrawingReview_GoldenHotel()
    {
        using var run = new LiveRun("shop-review", runCap: 2.60m, edit: (gate, tables) =>
        {
            if (gate != ShopDrawingReviewTool.GateSheets) return true;
            foreach (var r in tables[0].Rows)
                r[ReviewTables.ColReview] = ShopSheets.Any(s => (r.GetValueOrDefault(ReviewTables.ColSheet) ?? "").Contains(s, StringComparison.OrdinalIgnoreCase)) ? "Y" : "N";
            return true;
        });
        var project = new ProjectContext(Path.Combine(Live, "GoldenHotel"));
        var inputs = new Dictionary<string, string>
        {
            [ShopDrawingReviewTool.InputShop] = Path.Combine(project.Root, @"Drafting\2 Shop PDF Files\Golden Hotel Units (U).pdf"),
            [ShopDrawingReviewTool.InputArch] = Path.Combine(project.Root, @"Drafting\0 Architecturals\PDFs\05_The Golden Hotel - Guestrooms Drawings (90_ CDs).pdf"),
        };
        var outcome = await run.RunAsync(run.Tool<ShopDrawingReviewTool>(), project, inputs);

        var sb = new StringBuilder();
        sb.AppendLine($"Outcome ok={outcome.Ok}: {outcome.Summary}");
        var f = run.Host.Gates.LastOrDefault(g => g.Gate == ShopDrawingReviewTool.GateFindings).Tables;
        if (f is not null)
            foreach (var r in f[0].Rows)
                sb.AppendLine($"{r.GetValueOrDefault(ReviewTables.ColNo)} {r.GetValueOrDefault(ReviewTables.ColSheet)} [{r.GetValueOrDefault(ReviewTables.ColCategory)}/{r.GetValueOrDefault(ReviewTables.ColSeverity)}] " +
                              $"{r.GetValueOrDefault(ReviewTables.ColTitle)} :: {r.GetValueOrDefault(ReviewTables.ColDetail)}");
        sb.AppendLine("Warnings:");
        foreach (var w in run.Scope.Warnings) sb.AppendLine("  " + w);

        // Render the redline pages (comment log + reviewed sheets) for a visual check.
        if (outcome.Outputs.FirstOrDefault()?.TargetPath is { } redline && File.Exists(redline))
        {
            var pdf = run.Services.GetRequiredService<IPdfService>();
            using var doc = pdf.Open(redline);
            var png = Path.Combine(run.Dir, "png");
            Directory.CreateDirectory(png);
            for (int p = 0; p < doc.PageCount; p++)
            {
                var text = string.Join(" ", doc.Words(p).Select(w => w.Text));
                if (p > 1 && !ShopSheets.Any(s => text.Contains(s, StringComparison.OrdinalIgnoreCase))) continue;
                File.WriteAllBytes(Path.Combine(png, $"p{p + 1:00}.png"), await doc.RenderPngAsync(p, 2400));
            }
            sb.AppendLine($"Redline: {redline} ({doc.PageCount} pages), PNGs in {png}");
        }
        run.Report(sb.ToString());
    }

    // ------------------------------------------------------------------------------------------------
    // 4. Materials extraction alone on the Golden Hotel finish schedule (A10.01); nothing written.
    // ------------------------------------------------------------------------------------------------
    [LiveFact]
    public async Task Run4_MaterialsExtraction_GoldenHotel()
    {
        using var run = new LiveRun("gh-materials", runCap: 1.50m, edit: (gate, tables) =>
        {
            if (gate == "Confirm the finish schedule sheets")
            {
                foreach (var r in tables[0].Rows)
                    r["Use"] = (r.GetValueOrDefault("Sheet") ?? "").Contains("A10.01", StringComparison.OrdinalIgnoreCase) ? "Y" : "N";
                if (!tables[0].Rows.Any(r => r["Use"] == "Y"))
                    tables[0].Rows.Add(new Dictionary<string, string> { ["Page"] = "71", ["Sheet"] = "A10.01", ["Title"] = "FINISH SCHEDULE (added)", ["Use"] = "Y" });
                return true;
            }
            return gate != "Review the materials list"; // stop at the list: extraction only, nothing written
        });
        var project = new ProjectContext(Path.Combine(Live, "GoldenHotel"));
        var inputs = new Dictionary<string, string>
        {
            [FinishHardwarePackageTool.InputPdf] = Path.Combine(project.Root, @"Drafting\0 Architecturals\PDFs\05_The Golden Hotel - Guestrooms Drawings (90_ CDs).pdf"),
        };
        var outcome = await run.RunAsync(run.Tool<FinishHardwarePackageTool>(), project, inputs);

        var sb = new StringBuilder();
        sb.AppendLine($"Outcome ok={outcome.Ok}: {outcome.Summary}");
        var list = run.Host.Gates.LastOrDefault(g => g.Gate == "Review the materials list").Tables;
        if (list is not null)
            foreach (var t in list)
            {
                sb.AppendLine($"{t.Title} ({t.Rows.Count}):");
                foreach (var r in t.Rows) sb.AppendLine("  " + string.Join(" | ", t.Columns.Select(c => r.GetValueOrDefault(c))));
            }
        sb.AppendLine("Warnings:");
        foreach (var w in run.Scope.Warnings) sb.AppendLine("  " + w);
        run.Report(sb.ToString());
    }

    // ------------------------------------------------------------------------------------------------

    private static List<string> TagsOf(string folder) =>
        Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*.dwg").Select(Path.GetFileNameWithoutExtension)
                .Where(n => !n!.StartsWith('_')).Select(n => n!.Split(' ')[0].ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal).ToList()
            : [];

    private static void Compare(StringBuilder sb, string what, IReadOnlyCollection<string> reference, IReadOnlyCollection<string> got)
    {
        var g = got.Select(t => t.Trim().ToUpperInvariant()).Where(t => t.Length > 0).ToHashSet();
        var r = reference.ToHashSet();
        var hit = r.Intersect(g).Count();
        sb.AppendLine(CultureInfo.InvariantCulture, $"{what}: reference {r.Count}, got {g.Count}, matched {hit} (recall {(r.Count == 0 ? 0 : 100.0 * hit / r.Count):0}%)");
        sb.AppendLine($"  missing: {string.Join(", ", r.Except(g).Order(StringComparer.Ordinal))}");
        sb.AppendLine($"  extra:   {string.Join(", ", g.Except(r).Order(StringComparer.Ordinal))}");
    }

    private static string S(JsonElement e, string p) => e.TryGetProperty(p, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString() : "";
    private static string Norm(string? s) => Regex.Replace((s ?? "").ToUpperInvariant(), @"\s+", "");
}
