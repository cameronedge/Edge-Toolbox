using System.Text.RegularExpressions;
using Toolbox.Documents;
using Toolbox.Documents.Excel;
using Toolbox.Tools.DoorSchedule;
using Toolbox.Tools.Materials;
using Toolbox.Tools.Narrative;

namespace Toolbox.Tools.Scope;

/// <summary>Which schedules a tool reads, so the scope panel shows the right groups.</summary>
public enum ScopeDomain { Doors, Finish }

/// <summary>Options a run or an estimate gets from the scope panel.</summary>
public static class ScopeOptions
{
    /// <summary>Options key; value <see cref="UseSaved"/> = read the confirmed scope.json and scope the run to it.</summary>
    public const string Key = "scope";
    public const string UseSaved = "saved";

    public static bool Wants(IReadOnlyDictionary<string, string>? options) =>
        options is not null && options.TryGetValue(Key, out var v) && v.Equals(UseSaved, StringComparison.OrdinalIgnoreCase);

    /// <summary>The confirmed scope when the options ask for it, else null (the run is not scoped).</summary>
    public static ProjectScope? Confirmed(Toolbox.Core.IProjectContext? project, IReadOnlyDictionary<string, string>? options, ScopeDomain domain) =>
        Wants(options) ? ScopeStore.LoadConfirmed(project, domain) : null;
}

/// <summary>
/// Optional: a tool whose run can be cut to Edge's scope. The proposal is local and free (narrative through
/// <see cref="NarrativeLoader"/>, the schedule's vector text); it never calls Claude.
/// </summary>
public interface IScopeAware
{
    ScopeDomain ScopeDomain { get; }
    Task<ScopeProposal?> ProposeScopeAsync(CostEstimateContext ctx, CancellationToken ct = default);
}

/// <summary>What the schedule sheets print, from their vector text: door numbers, set numbers, tags, and each door's set.</summary>
public sealed class ScheduleInventory
{
    /// <summary>Key -> sheet it is on.</summary>
    public Dictionary<string, string> Doors { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Sets { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Door -> hardware set, where the set column was read off the vector text.</summary>
    public Dictionary<string, string> DoorSets { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> Of(ScopeKind kind) => kind switch
    {
        ScopeKind.Door => Doors,
        ScopeKind.HardwareSet => Sets,
        ScopeKind.Tag => Tags,
        _ => new Dictionary<string, string>(),
    };

    private static readonly Regex SetHeading = new(@"(?:HARDWARE|HDW|HW)\.?\s+SET\s*(?:NO\.?\s*)?(?:#\s*)?([A-Z]?\d{1,3}[A-Z]?)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Mark = new(@"\b[A-Z]{1,4}-\d{1,4}[A-Z]?\b", RegexOptions.Compiled);

    public static ScheduleInventory ForDoors(IPdfDocument doc, IEnumerable<int> pages)
    {
        var inv = new ScheduleInventory();
        foreach (var p in pages)
        {
            var sheet = doc.SheetNumber(p) is { Length: > 0 } s ? s : $"p{p + 1}";
            var text = DoorScheduleTool.SheetText(doc, p);
            var (hasDoors, hasSets) = DoorScheduleTool.SheetHolds(text);
            if (hasDoors)
            {
                var area = ScheduleTiler.AreaFor(doc, p, ScheduleArea.Doors);
                var rows = ScheduleRows.DoorRows(doc, p, area);
                IEnumerable<string> keys = rows.Count > 0 ? rows.Select(r => r.Key)
                    : doc.Words(p).Select(w => ScheduleRows.Clean(w.Text)).Where(ScheduleRows.IsDoorTag);
                foreach (var k in keys) inv.Doors.TryAdd(k, sheet);
                foreach (var (door, set) in ScheduleRows.SetsOfDoors(doc, p, area)) inv.DoorSets.TryAdd(door, set);
            }
            if (hasSets)
            {
                var boxes = ScheduleRows.SetBoxes(doc, p, ScheduleTiler.AreaFor(doc, p, ScheduleArea.HardwareSets));
                IEnumerable<string> sets = boxes.Count > 0 ? boxes.Select(b => b.Number)
                    : SetHeading.Matches(text).Select(m => ProjectScope.Normalize(ScopeKind.HardwareSet, m.Groups[1].Value));
                foreach (var n in sets) inv.Sets.TryAdd(n, sheet);
            }
        }
        return inv;
    }

    /// <summary>The marks inside each finish schedule's area (the same count the estimate uses).</summary>
    public static ScheduleInventory ForFinish(IPdfDocument doc, IEnumerable<int> pages)
    {
        var inv = new ScheduleInventory();
        foreach (var p in pages)
        {
            var sheet = doc.SheetNumber(p) is { Length: > 0 } s ? s : $"p{p + 1}";
            var area = ScheduleTiler.AreaFor(doc, p, ScheduleArea.Finish);
            foreach (Match m in Mark.Matches(FinishSheetFinder.TextIn(doc, p, area).ToUpperInvariant()))
                if (!m.Value.StartsWith("VE-", StringComparison.Ordinal)) inv.Tags.TryAdd(m.Value, sheet);
        }
        return inv;
    }
}

/// <summary>A proposed (or saved) scope with what the schedule shows that it doesn't, and the reverse.</summary>
public sealed class ScopeProposal
{
    public required ScopeDomain Domain { get; init; }
    public required ProjectScope Scope { get; init; }
    public required ScheduleInventory Inventory { get; init; }
    public List<string> Notes { get; } = [];

    public IReadOnlyList<ScopeKind> Kinds => Domain == ScopeDomain.Doors ? [ScopeKind.Door, ScopeKind.HardwareSet] : [ScopeKind.Tag];

    /// <summary>On the schedule, not in scope (missing from the scope, or excluded / VE / by others).</summary>
    public IReadOnlyList<(ScopeKind Kind, string Key, string Sheet, ScopeItem? Item)> OnScheduleNotInScope =>
        Kinds.SelectMany(k => Inventory.Of(k).Where(kv => Scope.Find(k, kv.Key) is not { InScope: true })
                .OrderBy(kv => kv.Key, KeyOrder.Instance).Select(kv => (k, kv.Key, kv.Value, Scope.Find(k, kv.Key))))
            .ToList();

    /// <summary>In scope, not printed on the schedule sheets.</summary>
    public IReadOnlyList<ScopeItem> InScopeNotOnSchedule =>
        Kinds.SelectMany(k => Scope.Of(k).Where(i => i.InScope && !Inventory.Of(k).ContainsKey(i.Key))).ToList();
}

/// <summary>
/// Builds the scope cheaply, in order: the narrative (local parsing), the saved scope (the user's decisions win), then the
/// schedule's vector text for what both leave open. Never calls Claude; the takeoff is read during the run, and only
/// for the tags the scope leaves open.
/// </summary>
public static class ScopeBuilder
{
    public static ScopeProposal Propose(ScopeDomain domain, ProjectScope? saved, ProjectScope? fromNarrative, ScheduleInventory inventory)
    {
        var scope = saved?.Clone() ?? new ProjectScope();
        if (fromNarrative is not null)
        {
            foreach (var i in fromNarrative.Items) scope.Set(i);
            foreach (var c in fromNarrative.Counts.Where(c => !scope.Counts.Contains(c))) scope.Counts.Add(c);
            foreach (var s in fromNarrative.Sources.Where(s => !scope.Sources.Contains(s))) scope.Sources.Add(s);
        }
        var p = new ScopeProposal { Domain = domain, Scope = scope, Inventory = inventory };
        if (domain == ScopeDomain.Doors) FillDoors(p); else FillTags(p);
        return p;
    }

    /// <summary>A confirmed scope against the schedule as it is now: nothing is ticked for the user.</summary>
    public static ScopeProposal Against(ScopeDomain domain, ProjectScope scope, ScheduleInventory inventory) =>
        new() { Domain = domain, Scope = scope, Inventory = inventory };

    /// <summary>
    /// The allow-list for one sheet: the in-scope keys printed on it, plus in-scope keys the vector text doesn't show
    /// anywhere (a sheet without vector text; Claude then reports them as not found). Empty = nothing to read on this sheet.
    /// </summary>
    public static IReadOnlyCollection<string> AllowOnSheet(IReadOnlySet<string> allow, IReadOnlyDictionary<string, string> printed, string sheet) =>
        allow.Where(k => !printed.TryGetValue(k, out var s) || s.Equals(sheet, StringComparison.OrdinalIgnoreCase))
            .Order(KeyOrder.Instance).ToList();

    private static void FillDoors(ScopeProposal p)
    {
        var scope = p.Scope;
        var inv = p.Inventory;
        int onSchedule = inv.Doors.Count;
        var explicitDoors = scope.Of(ScopeKind.Door).Where(i => i.InScope).ToList();
        int? count = scope.CountOf(ScopeKind.Door);
        var countText = scope.Counts.Where(c => c.Kind == ScopeKind.Door).OrderByDescending(c => c.Quantity).Select(c => c.Evidence).FirstOrDefault();
        bool tickAll;
        string why;
        if (count is { } n && n >= onSchedule)
        {
            tickAll = true;
            why = $"the narrative carries {n} openings and the schedule lists {onSchedule}";
        }
        else if (explicitDoors.Count > 0)
        {
            tickAll = false;
            why = "";
            p.Notes.Add($"The narrative names {explicitDoors.Count} door(s); the other {onSchedule - explicitDoors.Count(d => inv.Doors.ContainsKey(d.Key))} " +
                        "on the schedule are left unticked. Tick any that are Edge's.");
        }
        else
        {
            tickAll = true;
            why = count is { } m ? $"the narrative carries {m} openings, the schedule lists {onSchedule}: untick the ones that are not Edge's"
                                 : "the narrative lists no door numbers";
            if (count is not null) p.Notes.Add($"The narrative carries {count} openings and the schedule lists {onSchedule}. Untick the openings that are not Edge's.");
        }
        if (tickAll)
            foreach (var d in inv.Doors.Keys)
                if (scope.Find(ScopeKind.Door, d) is null)
                    scope.Set(new ScopeItem(ScopeKind.Door, d, ScopeItemStatus.InScope, ScopeSource.Schedule, countText is null ? why : $"{why}; {countText}"));

        // sets: the narrative's, plus the set of every in-scope door the vector text maps
        var inDoors = scope.InScope(ScopeKind.Door);
        foreach (var (door, set) in inv.DoorSets)
            if (inDoors.Contains(door) && scope.Find(ScopeKind.HardwareSet, set) is null)
                scope.Set(new ScopeItem(ScopeKind.HardwareSet, set, ScopeItemStatus.InScope, ScopeSource.Schedule, $"set of door {door}"));
        if (inv.DoorSets.Count == 0)
            foreach (var s in inv.Sets.Keys)
                if (scope.Find(ScopeKind.HardwareSet, s) is null)
                    scope.Set(new ScopeItem(ScopeKind.HardwareSet, s, ScopeItemStatus.InScope, ScopeSource.Schedule,
                        "the doors' sets couldn't be read off the schedule, so every set is ticked"));
    }

    private static void FillTags(ScopeProposal p)
    {
        var scope = p.Scope;
        bool anyTags = scope.Of(ScopeKind.Tag).Count > 0;
        foreach (var t in p.Inventory.Tags.Keys)
        {
            if (scope.Find(ScopeKind.Tag, t) is not null) continue;
            if (FinishHardwarePackageTool.IsCabinetHardwareMark(t))
                scope.Set(new ScopeItem(ScopeKind.Tag, t, ScopeItemStatus.InScope, ScopeSource.Schedule, "cabinet hardware is usually Edge's"));
            else if (!anyTags)
                scope.Set(new ScopeItem(ScopeKind.Tag, t, ScopeItemStatus.InScope, ScopeSource.Schedule, "no tags in the narrative, so every scheduled tag is ticked"));
        }
        if (!anyTags) p.Notes.Add("The narrative names no tags; every tag on the schedule is ticked. The takeoff is read during the run.");
    }

    /// <summary>The narrative's scope items, read locally (null when the narrative needs the column question first).</summary>
    public static ProjectScope? FromNarrative(IExcelService excel, string? path, Toolbox.Core.IProjectContext? project)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var n = NarrativeLoader.TryLoadLocal(excel, path, project);
        return n is null ? null : NarrativeScope.Build(n, Path.GetFileName(path));
    }

    /// <summary>The takeoff's decisions added to a scope (source Takeoff; the user's items are kept).</summary>
    public static void AddTakeoff(ProjectScope scope, ScopeDecisions takeoff)
    {
        foreach (var (mark, status) in takeoff.Status)
        {
            var s = status switch
            {
                ScopeStatus.InScope => ScopeItemStatus.InScope,
                ScopeStatus.VeRemoved => ScopeItemStatus.VeRemoved,
                ScopeStatus.ByOthers => ScopeItemStatus.ByOthers,
                ScopeStatus.Excluded => ScopeItemStatus.Excluded,
                _ => (ScopeItemStatus?)null,
            };
            if (s is null) continue;
            if (scope.Find(ScopeKind.Tag, mark) is { Source: ScopeSource.User or ScopeSource.Narrative }) continue;
            scope.Set(new ScopeItem(ScopeKind.Tag, mark, s.Value, ScopeSource.Takeoff, "takeoff"));
        }
    }

    /// <summary>
    /// The confirmed scope written back to <see cref="ScopeDecisions"/> for the house rules step: every tag the scope names,
    /// with its status.
    /// </summary>
    public static ScopeDecisions ToDecisions(ProjectScope scope)
    {
        var d = new ScopeDecisions();
        foreach (var i in scope.Of(ScopeKind.Tag))
            d.Status[i.Key] = i.Status switch
            {
                ScopeItemStatus.InScope => ScopeStatus.InScope,
                ScopeItemStatus.VeRemoved => ScopeStatus.VeRemoved,
                ScopeItemStatus.ByOthers => ScopeStatus.ByOthers,
                _ => ScopeStatus.Excluded,
            };
        return d;
    }
}

/// <summary>The safety net: what a scoped run left out or couldn't find, listed in the output instead of dropped silently.</summary>
public sealed record OutOfScopeEntry(string Group, string Kind, string Item, string Sheet, string Reason);

public static class OutOfScope
{
    public const string SheetName = "Out of scope";
    public const string NotInScopeGroup = "On the schedule, not in scope";
    public const string NotFoundGroup = "In scope, not found on the schedule";

    public static string KindLabel(ScopeKind k) => k switch
    {
        ScopeKind.Door => "Door",
        ScopeKind.HardwareSet => "Hardware set",
        ScopeKind.Tag => "Tag",
        ScopeKind.Room => "Room",
        _ => "Work order",
    };

    public static string StatusLabel(ScopeItemStatus s) => s switch
    {
        ScopeItemStatus.InScope => "In scope",
        ScopeItemStatus.Excluded => "Excluded",
        ScopeItemStatus.VeRemoved => "VE removed",
        _ => "By others",
    };

    /// <summary>The out-of-scope and not-found entries of a proposal (the scope the run used against the schedule).</summary>
    public static List<OutOfScopeEntry> From(ScopeProposal p)
    {
        var list = new List<OutOfScopeEntry>();
        foreach (var (k, key, sheet, item) in p.OnScheduleNotInScope)
            list.Add(new OutOfScopeEntry(NotInScopeGroup, KindLabel(k), key, sheet,
                item is null ? "not in Edge's scope" : $"{StatusLabel(item.Status)}{(item.Evidence.Length > 0 ? " - " + item.Evidence : "")}"));
        foreach (var i in p.InScopeNotOnSchedule)
            list.Add(new OutOfScopeEntry(NotFoundGroup, KindLabel(i.Kind), i.Key, "", i.Evidence.Length > 0 ? i.Evidence : "in Edge's scope"));
        return list;
    }

    public static IReadOnlyList<ScopeNoteRow> Rows(IEnumerable<OutOfScopeEntry> entries) =>
        entries.Select(e => new ScopeNoteRow(e.Group, e.Kind, e.Item, e.Sheet, e.Reason)).ToList();
}
