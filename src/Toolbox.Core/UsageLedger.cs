using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Toolbox.Core;

/// <summary>One run's Claude spend. Never holds document text, pricing from narratives, or the API key.</summary>
public sealed record UsageEntry(
    DateTimeOffset Date,
    string Tool,
    string Project,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    string Status,
    string? RunId = null,
    decimal? EstimateLowUsd = null,   // the estimate shown before Run, when the tool gave one
    decimal? EstimateHighUsd = null)
{
    [JsonIgnore] public string Month => UsageLedger.MonthOf(Date);
}

public sealed record UsageByTool(string Tool, int Runs, decimal CostUsd);

/// <summary>
/// The user's own Claude spend ledger: %LOCALAPPDATA%\EdgeToolbox\usage.json, one entry per run that called Claude
/// (failed and cancelled runs included). Written at run end by the run log, so it never scans project folders.
/// A ledger failure never breaks a tool.
/// </summary>
public sealed class UsageLedger
{
    public const string FileName = "usage.json";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly object Gate = new();

    public UsageLedger(string? root = null)
    {
        FilePath = Path.Combine(root ?? AppPaths.LocalRoot, FileName);
    }

    public string FilePath { get; }

    /// <summary>Raised after an entry is saved (on the thread that recorded it).</summary>
    public event EventHandler<UsageEntry>? Recorded;

    public static string MonthOf(DateTimeOffset date) => date.ToLocalTime().ToString("yyyy-MM", CultureInfo.InvariantCulture);
    public static string MonthOf(DateTime date) => date.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    public IReadOnlyList<UsageEntry> Entries()
    {
        lock (Gate) return Read();
    }

    public bool Record(UsageEntry entry)
    {
        lock (Gate)
        {
            try
            {
                var list = Read().ToList();
                list.Add(entry);
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(new LedgerFile { Entries = list }, Json)); // safe-write-ok: the app's own %LOCALAPPDATA%\EdgeToolbox\usage.json temp
                File.Move(tmp, FilePath, overwrite: true); // safe-write-ok: atomic replace of the app's own %LOCALAPPDATA% ledger, never a project file
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
        try { Recorded?.Invoke(this, entry); } catch { /* a listener never breaks the run */ }
        return true;
    }

    public decimal MonthTotal(DateTime now) => Summary.MonthTotal(Entries(), MonthOf(now));

    private List<UsageEntry> Read()
    {
        try
        {
            if (!File.Exists(FilePath)) return [];
            return JsonSerializer.Deserialize<LedgerFile>(File.ReadAllText(FilePath), Json)?.Entries ?? [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    private sealed class LedgerFile
    {
        public int Version { get; set; } = 1;
        public List<UsageEntry> Entries { get; set; } = [];
    }

    /// <summary>Totals over ledger entries (pure, for the meter and its breakdown).</summary>
    public static class Summary
    {
        public static decimal MonthTotal(IEnumerable<UsageEntry> entries, string month) =>
            entries.Where(e => e.Month == month).Sum(e => e.CostUsd);

        public static IReadOnlyList<UsageByTool> ByTool(IEnumerable<UsageEntry> entries, string month) =>
            entries.Where(e => e.Month == month)
                .GroupBy(e => e.Tool, StringComparer.OrdinalIgnoreCase)
                .Select(g => new UsageByTool(g.Key, g.Count(), g.Sum(e => e.CostUsd)))
                .OrderByDescending(t => t.CostUsd).ThenBy(t => t.Tool, StringComparer.OrdinalIgnoreCase)
                .ToList();

        public static IReadOnlyList<UsageEntry> Recent(IEnumerable<UsageEntry> entries, int count = 10) =>
            entries.OrderByDescending(e => e.Date).Take(count).ToList();
    }
}

public enum BudgetLevel { NoLimit, Normal, Warning, Over }

/// <summary>The optional monthly Claude budget: amber at 80%, red over it, and a question before a Claude run when over.</summary>
public static class ClaudeBudget
{
    public const double WarnAt = 0.8;

    public static BudgetLevel Level(decimal spent, decimal? budget) =>
        budget is not { } b || b <= 0 ? BudgetLevel.NoLimit :
        spent > b ? BudgetLevel.Over :
        spent >= b * (decimal)WarnAt ? BudgetLevel.Warning :
        BudgetLevel.Normal;

    /// <summary>True when the run uses Claude and this month's spend is over the budget.</summary>
    public static bool NeedsConfirm(bool usesClaude, decimal spent, decimal? budget) =>
        usesClaude && Level(spent, budget) == BudgetLevel.Over;

    /// <summary>Runs estimated over this ask first unless the user changes it in Settings (empty = never ask).</summary>
    public const decimal DefaultConfirmOverUsd = 2.00m;

    /// <summary>
    /// The ONE question asked before a Claude run, or null when it can start without asking. It covers both reasons to
    /// ask: this month's spend is over the budget, and the run's estimate (the high end) is over the Settings threshold.
    /// </summary>
    public static string? RunConfirmText(bool usesClaude, decimal spent, decimal? budget, decimal? estimateUsd, decimal? confirmOverUsd)
    {
        if (!usesClaude) return null;
        bool overBudget = Level(spent, budget) == BudgetLevel.Over;
        bool big = estimateUsd is { } e && confirmOverUsd is { } c && e > c;
        string Money(decimal v) => "$" + v.ToString("0.00", CultureInfo.InvariantCulture);
        if (overBudget && big)
            return $"You're over your monthly Claude budget ({Money(budget!.Value)}), and this run is estimated at about {Money(estimateUsd!.Value)}. Run it anyway?";
        if (overBudget) return ConfirmText(budget!.Value);
        if (big) return $"This run is estimated at about {Money(estimateUsd!.Value)}. Run it?";
        return null;
    }

    public static string ConfirmText(decimal budget) =>
        $"You're over your monthly Claude budget (${budget.ToString("0.00", CultureInfo.InvariantCulture)}). Run anyway?";

    /// <summary>Parses the Settings text: empty means no limit; null result with false means the text isn't a positive amount.</summary>
    public static bool TryParse(string? text, out decimal? budget)
    {
        budget = null;
        var t = (text ?? "").Trim().TrimStart('$').Trim();
        if (t.Length == 0) return true;
        if (decimal.TryParse(t, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) && v > 0) { budget = v; return true; }
        return false;
    }
}
