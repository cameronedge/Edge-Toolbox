using System.Globalization;

namespace Toolbox.Tools.ShopReview;

/// <summary>The two review gates as editable tables, and reading the user's edits back.</summary>
public static class ReviewTables
{
    public const string ColPage = "Page", ColSheet = "Sheet", ColTitle = "Title", ColReview = "Review Y/N";
    public const string ColNo = "#", ColCategory = "Category", ColSeverity = "Severity", ColDetail = "Detail", ColInclude = "Include Y/N";

    public static readonly IReadOnlyList<string> SheetColumns = [ColPage, ColSheet, ColTitle, ColReview];
    public static readonly IReadOnlyList<string> FindingColumns = [ColNo, ColSheet, ColCategory, ColSeverity, ColTitle, ColDetail, ColInclude];

    public static bool IsYes(string? v)
    {
        var t = (v ?? "").Trim().ToUpperInvariant();
        return t is "Y" or "YES" or "TRUE" or "X" or "1";
    }

    // ---------------- gate 1: sheets ----------------

    /// <summary>Sheets without a sheet number (blank, cover-like) start unticked.</summary>
    public static ReviewTable Sheets(string shopFile, IReadOnlyList<SheetEntry> shop)
    {
        var rows = shop.Select(s => new Dictionary<string, string>
        {
            [ColPage] = (s.Page + 1).ToString(CultureInfo.InvariantCulture),
            [ColSheet] = s.Number ?? "",
            [ColTitle] = s.Title,
            [ColReview] = s.Number is null ? "N" : "Y",
        }).ToList();
        var flags = new Dictionary<int, string>();
        for (int i = 0; i < shop.Count; i++)
            if (shop[i].Number is null) flags[i] = "No sheet number found on this page.";
        return new ReviewTable
        {
            Title = $"Shop sheets to review ({shopFile})",
            Columns = SheetColumns,
            Rows = rows,
            Flags = flags,
            ReadOnlyColumns = [ColPage],
        };
    }

    public static IReadOnlyList<SheetEntry> SheetsFromReview(IReadOnlyList<SheetEntry> shop, IReadOnlyList<Dictionary<string, string>> rows)
    {
        var byPage = shop.ToDictionary(s => s.Page);
        var list = new List<SheetEntry>();
        foreach (var r in rows)
        {
            if (!int.TryParse(r.GetValueOrDefault(ColPage), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)) continue;
            if (!byPage.TryGetValue(p - 1, out var s) || !IsYes(r.GetValueOrDefault(ColReview))) continue;
            var num = r.GetValueOrDefault(ColSheet)?.Trim();
            list.Add(s with
            {
                Number = string.IsNullOrEmpty(num) ? s.Number : num.ToUpperInvariant(),
                Title = r.GetValueOrDefault(ColTitle)?.Trim() ?? s.Title,
            });
        }
        return list.OrderBy(s => s.Page).ToList();
    }

    // ---------------- gate 2: findings ----------------

    public static ReviewTable Findings(IReadOnlyList<Finding> findings)
    {
        var rows = findings.Select((f, i) => new Dictionary<string, string>
        {
            [ColNo] = (i + 1).ToString(CultureInfo.InvariantCulture),
            [ColSheet] = f.Sheet,
            [ColCategory] = FindingCategories.Display(f.Category),
            [ColSeverity] = f.Severity,
            [ColTitle] = f.Title,
            [ColDetail] = f.Detail + (f.SuggestedFix is { Length: > 0 } fix ? $" FIX: {fix}" : ""),
            [ColInclude] = "Y",
        }).ToList();
        var flags = new Dictionary<int, string>();
        for (int i = 0; i < findings.Count; i++)
            if (findings[i].Flags.Count > 0) flags[i] = string.Join("; ", findings[i].Flags);
        return new ReviewTable
        {
            Title = $"Review findings ({findings.Count})",
            Columns = FindingColumns,
            Rows = rows,
            Flags = flags,
            ReadOnlyColumns = [ColNo, ColSheet],
        };
    }

    /// <summary>Applies edits (category, severity, title, detail) and Include; returns the kept findings, numbered R-01...</summary>
    public static IReadOnlyList<Finding> FindingsFromReview(IReadOnlyList<Finding> findings, IReadOnlyList<Dictionary<string, string>> rows)
    {
        var kept = new List<Finding>();
        foreach (var r in rows)
        {
            if (!int.TryParse(r.GetValueOrDefault(ColNo), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) continue;
            if (n < 1 || n > findings.Count) continue;
            var f = findings[n - 1];
            f.Include = IsYes(r.GetValueOrDefault(ColInclude));
            if (!f.Include) continue;
            if (r.TryGetValue(ColCategory, out var cat) && !string.IsNullOrWhiteSpace(cat)) f.Category = FindingCategories.Parse(cat);
            if (Severities.Parse(r.GetValueOrDefault(ColSeverity)) is { } sev) f.Severity = sev;
            if (r.TryGetValue(ColTitle, out var t) && !string.IsNullOrWhiteSpace(t)) f.Title = t.Trim();
            if (r.TryGetValue(ColDetail, out var d) && d is not null)
            {
                var detail = d.Trim();
                // The table shows "detail FIX: x"; keep the fix separate only if the user left it unchanged.
                if (f.SuggestedFix is { Length: > 0 } fix && detail.EndsWith($" FIX: {fix}", StringComparison.Ordinal))
                    detail = detail[..^($" FIX: {fix}".Length)];
                else f.SuggestedFix = null;
                f.Detail = detail;
            }
            kept.Add(f);
        }
        var ordered = kept.Distinct().OrderBy(f => f.ShopPage).ThenBy(f => f.Box.Y).ThenBy(f => f.Box.X).ToList();
        for (int i = 0; i < ordered.Count; i++) ordered[i].Number = $"R-{i + 1:00}";
        return ordered;
    }
}
