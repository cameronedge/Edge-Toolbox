using System.Text.RegularExpressions;
using Toolbox.Tools.Narrative;
using Toolbox.Tools.WoPackages;

namespace Toolbox.Tools.ShopReview;

/// <summary>A pairing suggestion from Claude ("shopreview.plan-pairs").</summary>
public sealed record ClaudePairs(int ShopPage, string? Sheet, string Title, IReadOnlyList<(string Sheet, string Why)> Arch);

/// <summary>
/// Pairs each shop sheet with the arch pages to review it against. Order of trust:
/// 1. refs printed on the shop sheet ("SEE 10/A09.00", "Arch Ref: A10.00") that resolve in the arch set;
/// 2. Claude's picks (only sheets that exist in the arch set);
/// 3. the schedule sheets (A10.xx, door / finish / interior schedules) - always added, up to <see cref="MaxSchedules"/>.
/// </summary>
public sealed partial class PairPlanner(IReadOnlyList<SheetEntry> arch)
{
    public int MaxLinked { get; init; } = 4;
    public int MaxSchedules { get; init; } = 2;

    private readonly SheetIndex _index = new(arch.Select(a => a.Number).ToList());

    /// <summary>Arch schedule pages: A10.xx / I10.xx, or an A/I/ID sheet titled DOOR / FINISH / INTERIOR / HARDWARE SCHEDULE(S).</summary>
    public IReadOnlyList<SheetEntry> Schedules() =>
        arch.Where(IsSchedule).OrderBy(a => a.Title.Contains("DOOR", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(a => a.Page).ToList();

    public static bool IsSchedule(SheetEntry a)
    {
        var key = SheetKey.Parse(a.Number);
        if (key is null || key.Prefix is not ("A" or "I" or "ID")) return false;
        if (A10Rx().IsMatch(key.Number)) return true;
        return ScheduleTitleRx().IsMatch(a.Title ?? "");
    }

    [GeneratedRegex(@"^10\d{2}$")]
    private static partial Regex A10Rx();

    [GeneratedRegex(@"\b(DOOR|FINISH|INTERIOR|HARDWARE|MILLWORK)\b.*\bSCHEDULES?\b|\bSCHEDULES?\b.*\b(DOOR|FINISH|HARDWARE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ScheduleTitleRx();

    public SheetPair Plan(SheetEntry shop, IReadOnlyList<DrawingRef> refsOnSheet, ClaudePairs? claude)
    {
        var links = new List<ArchLink>();
        void Add(string sheet, PairReason why, IEnumerable<string> details, string? note)
        {
            var m = _index.Resolve(sheet);
            if (!m.Resolved) return;
            int page = m.Pages[0];
            var name = arch[page].Number ?? sheet;
            int at = links.FindIndex(l => l.Page == page);
            if (at >= 0)
            {
                var d = links[at].Details.Concat(details).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                links[at] = links[at] with { Details = d };
                return;
            }
            links.Add(new ArchLink(page, name, why, details.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), note));
        }

        foreach (var g in refsOnSheet.GroupBy(r => SheetKey.Normalize(r.Sheet)))
            Add(g.First().Sheet, PairReason.RefOnSheet, g.Where(r => r.Detail is not null).Select(r => r.Detail!), null);
        foreach (var (sheet, why) in claude?.Arch ?? [])
            Add(sheet, PairReason.Claude, [], string.IsNullOrWhiteSpace(why) ? null : why.Trim());

        var linked = links.Take(MaxLinked).ToList();
        int schedules = 0;
        foreach (var s in Schedules())
        {
            if (schedules >= MaxSchedules) break;
            schedules++;
            if (linked.Any(l => l.Page == s.Page)) continue;
            linked.Add(new ArchLink(s.Page, s.Label, PairReason.Schedule, [], "schedule"));
        }
        var title = string.IsNullOrWhiteSpace(shop.Title) && claude is not null ? claude.Title.Trim().ToUpperInvariant() : shop.Title;
        var number = shop.Number ?? (string.IsNullOrWhiteSpace(claude?.Sheet) ? null : claude!.Sheet!.Trim().ToUpperInvariant());
        return new SheetPair(shop with { Title = title, Number = number }, linked);
    }
}
