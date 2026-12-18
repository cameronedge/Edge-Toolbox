using System.Globalization;
using System.Text;
using System.Text.Json;
using Toolbox.Claude;
using Toolbox.Documents;
using Toolbox.Tools.Prompts;

namespace Toolbox.Tools.ShopReview;

/// <summary>An image sent to Claude plus the area of the page it shows (page points).</summary>
public sealed record LabelledImage(byte[] Png, string Label);

/// <summary>Builds and parses the two shop review prompts.</summary>
public static class ShopReviewPrompts
{
    public const string PlanPairsId = "shopreview.plan-pairs";
    public const string ReviewSheetId = "shopreview.review-sheet";

    /// <summary>Pinned review prompt version (v2: live Golden Hotel run, see the prompt's "changes" line).</summary>
    public const string ReviewSheetVersion = "2";
    public const string ShopSheetMarker = "SHOP SHEET UNDER REVIEW:";
    public const double LowConfidence = 0.7;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static ClaudeRequest PlanPairs(IReadOnlyList<SheetEntry> shop, IReadOnlyDictionary<int, IReadOnlyList<string>> refsByShopPage,
        IReadOnlyList<SheetEntry> arch, IReadOnlyList<LabelledImage> thumbnails, PromptRegistry prompts)
    {
        var p = prompts.Get(PlanPairsId, "1");
        var sb = new StringBuilder("SHOP SHEET LIST (page | sheet | title guess | arch refs printed on the sheet)\n");
        foreach (var s in shop)
        {
            var refs = refsByShopPage.TryGetValue(s.Page, out var r) && r.Count > 0 ? string.Join(", ", r) : "-";
            sb.Append(Inv, $"{s.Page + 1} | {s.Number ?? "?"} | {s.Title} | {refs}\n");
        }
        sb.Append("\nARCH SHEET LIST (page | sheet | title)\n");
        foreach (var a in arch) sb.Append(Inv, $"{a.Page + 1} | {a.Number ?? "?"} | {a.Title}\n");
        var parts = new List<ClaudePart> { new TextPart(sb.ToString()) };
        parts.AddRange(thumbnails.Select(t => (ClaudePart)new ImagePart(t.Png, t.Label)));
        return p.ToRequest(parts);
    }

    public static IReadOnlyList<ClaudePairs> ParsePlanPairs(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<ClaudePairs>();
        foreach (var s in doc.RootElement.GetProperty("shop_sheets").EnumerateArray())
        {
            var arch = s.GetProperty("arch").EnumerateArray()
                .Select(a => (Str(a, "sheet") ?? "", Str(a, "why") ?? "")).Where(a => a.Item1.Length > 0).ToList();
            // Page numbers in the prompt are 1-based.
            list.Add(new ClaudePairs(s.GetProperty("page").GetInt32() - 1, Str(s, "sheet"), Str(s, "title") ?? "", arch));
        }
        return list;
    }

    /// <summary>
    /// Part order: scope text, arch images (+ arch text), then the shop sheet (tiles + positioned text).
    /// </summary>
    public static ClaudeRequest ReviewSheet(SheetPair pair, (double W, double H) shopSize, string scopeText,
        IReadOnlyList<LabelledImage> archImages, string archText, IReadOnlyList<LabelledImage> shopTiles,
        IReadOnlyList<TextLine> shopLines, PromptRegistry prompts)
    {
        var p = prompts.Get(ReviewSheetId, ReviewSheetVersion);
        var parts = new List<ClaudePart>
        {
            new TextPart("SCOPE LINES\n" + (string.IsNullOrWhiteSpace(scopeText) ? "(none provided)" : scopeText)),
            new TextPart("ARCH SHEETS PAIRED WITH THIS SHOP SHEET: " +
                string.Join("; ", pair.Arch.Select(a => $"{a.Sheet} ({ReasonText(a)})"))),
        };
        parts.AddRange(archImages.Select(i => (ClaudePart)new ImagePart(i.Png, i.Label)));
        if (!string.IsNullOrWhiteSpace(archText)) parts.Add(new TextPart("ARCH TEXT\n" + archText));
        parts.Add(new TextPart(string.Create(Inv,
            $"{ShopSheetMarker} {pair.Shop.Label} \"{pair.Shop.Title}\" (shop page {pair.Shop.Page + 1}), page size {shopSize.W:0} x {shopSize.H:0} pt.")));
        parts.AddRange(shopTiles.Select(i => (ClaudePart)new ImagePart(i.Png, i.Label)));
        var sb = new StringBuilder("SHOP TEXT ([x, y, w, h] text)\n");
        foreach (var l in shopLines.Take(2500))
            sb.Append(Inv, $"[{l.Box.X:0}, {l.Box.Y:0}, {l.Box.W:0}, {l.Box.H:0}] {l.Text}\n");
        parts.Add(new TextPart(sb.ToString()));
        return p.ToRequest(parts) with { Effort = "high" };
    }

    private static string ReasonText(ArchLink a) => a.Reason switch
    {
        PairReason.RefOnSheet => "referenced on the shop sheet" + (a.Details.Count > 0 ? ", details " + string.Join(",", a.Details) : ""),
        PairReason.Claude => a.Note ?? "related",
        _ => "schedule",
    };

    /// <summary>
    /// Parses one sheet's findings and makes them safe to draw: boxes snapped to the anchor text when it is
    /// on the page, clamped inside the page, low-confidence or uncited "errors" turned into questions.
    /// </summary>
    public static IReadOnlyList<Finding> ParseFindings(string json, SheetEntry shop, (double W, double H) size,
        IReadOnlyList<TextLine> lines, IList<string>? notes = null)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<Finding>();
        if (notes is not null && doc.RootElement.TryGetProperty("reviewer_notes", out var rn))
            foreach (var n in rn.EnumerateArray()) if (n.GetString() is { Length: > 0 } s) notes.Add($"{shop.Label}: {s}");
        foreach (var e in doc.RootElement.GetProperty("findings").EnumerateArray())
        {
            var title = (Str(e, "title") ?? "").Trim();
            var detail = (Str(e, "detail") ?? "").Trim();
            if (title.Length == 0 && detail.Length == 0) continue;
            double conf = e.TryGetProperty("confidence", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDouble() : 0.5;
            var f = new Finding
            {
                ShopPage = shop.Page,
                Sheet = shop.Label,
                Category = FindingCategories.Parse(Str(e, "category")),
                Severity = Severities.Parse(Str(e, "severity")) ?? Severities.Question,
                Title = title.Length > 0 ? title : detail.Split('.')[0],
                Detail = detail,
                SuggestedFix = NullIfBlank(Str(e, "suggested_fix")),
                ArchRefs = StrArray(e, "arch_refs"),
                ScopeRefs = StrArray(e, "scope_refs"),
                Confidence = Math.Clamp(conf, 0, 1),
            };
            if (f.Severity == Severities.Error && f.Confidence < LowConfidence)
            {
                f.Severity = Severities.Question;
                f.Flags.Add("low confidence: shown as a question");
            }
            if (f.ArchRefs.Count == 0 && f.ScopeRefs.Count == 0 && f.Category != FindingCategories.SheetIndex)
            {
                if (f.Severity == Severities.Error) f.Severity = Severities.Question;
                f.Flags.Add("no arch or scope citation");
            }

            RectPt? box = null;
            if (e.TryGetProperty("box", out var b) && b.ValueKind == JsonValueKind.Object)
                box = new RectPt(Num(b, "x"), Num(b, "y"), Num(b, "w"), Num(b, "h"));
            var anchor = NullIfBlank(Str(e, "anchor_text"));
            var snapped = anchor is null ? null : Snap(anchor, lines, box);
            if (snapped is { } s2) box = s2;
            else if (anchor is not null) f.Flags.Add("anchor text not found on the sheet: check the cloud position");
            if (box is not { W: > 0, H: > 0 } bx || bx.X >= size.W || bx.Y >= size.H || bx.X + bx.W <= 0 || bx.Y + bx.H <= 0)
            {
                f.Flags.Add("no usable location: cloud placed at the title block");
                box = new RectPt(size.W * 0.86, size.H * 0.82, size.W * 0.12, size.H * 0.14);
            }
            f.Box = Normalize(box!.Value, size);
            if (e.TryGetProperty("leader", out var l) && l.ValueKind == JsonValueKind.Object)
                f.Leader = (Num(l, "x"), Num(l, "y"));
            list.Add(f);
        }
        return list;
    }

    /// <summary>Clamps into the page and gives tiny boxes a minimum size, growing around their centre.</summary>
    public static RectPt Normalize(RectPt r, (double W, double H) size)
    {
        const double min = 16;
        double w = Math.Max(r.W, min), h = Math.Max(r.H, min);
        double x = r.X - (w - r.W) / 2, y = r.Y - (h - r.H) / 2;
        w = Math.Min(w, size.W); h = Math.Min(h, size.H);
        x = Math.Clamp(x, 0, size.W - w); y = Math.Clamp(y, 0, size.H - h);
        return new RectPt(x, y, w, h);
    }

    /// <summary>The line holding the anchor text (nearest the model's box when it appears more than once), inflated a little.</summary>
    public static RectPt? Snap(string anchor, IReadOnlyList<TextLine> lines, RectPt? near)
    {
        var a = Squash(anchor);
        if (a.Length == 0) return null;
        var hits = lines.Where(l => Squash(l.Text).Contains(a, StringComparison.Ordinal)).ToList();
        if (hits.Count == 0) return null;
        var hit = near is { } n && n.W > 0
            ? hits.OrderBy(h => CalloutPlacer.Distance(h.Box, n)).First()
            : hits[0];
        var box = hit.Box;
        // Narrow to the matching part of the line when it is long: approximate by character share.
        var lt = Squash(hit.Text);
        int at = lt.IndexOf(a, StringComparison.Ordinal);
        if (lt.Length > a.Length * 2 && at >= 0)
        {
            double cw = box.W / lt.Length;
            box = new RectPt(box.X + at * cw, box.Y, Math.Max(cw * a.Length, 8), box.H);
        }
        double pad = Math.Max(3, box.H * 0.4);
        return CalloutPlacer.Inflate(box, pad);
    }

    private static string Squash(string s) => new string((s ?? "").Where(ch => !char.IsWhiteSpace(ch)).ToArray()).ToUpperInvariant();

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    private static IReadOnlyList<string> StrArray(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.Trim()).Where(x => x.Length > 0).ToList()
            : [];

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
