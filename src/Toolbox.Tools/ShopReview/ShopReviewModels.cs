using Toolbox.Documents;

namespace Toolbox.Tools.ShopReview;

/// <summary>One page of a drawing set: 0-based page, sheet number (null = none found) and title (may be empty).</summary>
public sealed record SheetEntry(int Page, string? Number, string Title)
{
    public string Label => Number ?? $"p{Page + 1}";
}

/// <summary>Why an arch sheet was paired with a shop sheet.</summary>
public enum PairReason { RefOnSheet, Claude, Schedule }

/// <summary>An arch page paired with a shop sheet. Details = detail numbers named by the refs ("10" of 10/A09.00).</summary>
public sealed record ArchLink(int Page, string Sheet, PairReason Reason, IReadOnlyList<string> Details, string? Note = null);

/// <summary>A shop sheet with the arch pages it is reviewed against (most relevant first).</summary>
public sealed record SheetPair(SheetEntry Shop, IReadOnlyList<ArchLink> Arch);

public static class FindingCategories
{
    public const string DoorSchedule = "door-schedule";
    public const string Handing = "handing";
    public const string Hardware = "hardware";
    public const string Assembly = "assembly";
    public const string Material = "material";
    public const string Size = "size";
    public const string SheetIndex = "sheet-index";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All = [DoorSchedule, Handing, Hardware, Assembly, Material, Size, SheetIndex, Other];

    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        [DoorSchedule] = "Door schedule",
        [Handing] = "Handing",
        [Hardware] = "Hardware set",
        [Assembly] = "Assembly type",
        [Material] = "Material grade",
        [Size] = "Sizes & thicknesses",
        [SheetIndex] = "Sheet index & titles",
        [Other] = "Other",
    };

    /// <summary>Display name ("Handing"); also the markup subject.</summary>
    public static string Display(string id) => Names.TryGetValue(id ?? "", out var n) ? n : Names[Other];

    /// <summary>Accepts an id ("handing") or a display name ("Hardware set"); unknown -> "other".</summary>
    public static string Parse(string? text)
    {
        var t = (text ?? "").Trim();
        if (Names.ContainsKey(t)) return Names.Keys.First(k => k.Equals(t, StringComparison.OrdinalIgnoreCase));
        foreach (var (id, name) in Names)
            if (name.Equals(t, StringComparison.OrdinalIgnoreCase)) return id;
        return Other;
    }
}

public static class Severities
{
    public const string Error = "error";
    public const string Question = "question";
    public const string Note = "note";
    public static readonly IReadOnlyList<string> All = [Error, Question, Note];

    public static string? Parse(string? text)
    {
        var t = (text ?? "").Trim().ToLowerInvariant();
        return t switch
        {
            "error" or "e" or "err" => Error,
            "question" or "q" or "confirm" => Question,
            "note" or "n" or "info" => Note,
            _ => null,
        };
    }

    public static string ColorHex(string severity) => severity switch
    {
        Question => "#E06C00",
        Note => "#1F5FBF",
        _ => "#FF0000",
    };
}

/// <summary>One review finding. Box/Leader are page points, top-left origin, on the SHOP page.</summary>
public sealed class Finding
{
    public required int ShopPage { get; init; }
    public required string Sheet { get; init; }
    public string Category { get; set; } = FindingCategories.Other;
    public string Severity { get; set; } = Severities.Question;
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? SuggestedFix { get; set; }
    public IReadOnlyList<string> ArchRefs { get; init; } = [];
    public IReadOnlyList<string> ScopeRefs { get; init; } = [];
    public RectPt Box { get; set; }
    public (double X, double Y)? Leader { get; set; }
    public double Confidence { get; init; } = 1;
    public bool Include { get; set; } = true;
    /// <summary>Why a reviewer should look closely (low confidence, box not anchored...). Shown as a row flag.</summary>
    public List<string> Flags { get; } = [];
    /// <summary>"R-01" once numbered for the redline.</summary>
    public string Number { get; set; } = "";
}
