using Toolbox.Documents;
using Toolbox.Tools.Materials;
using Toolbox.Tools.Scope;

namespace Toolbox.Tools.DoorSchedule;

/// <summary>
/// Scope Check for the door schedule: the doors and hardware sets Edge carries, proposed from the narrative and the
/// schedule's vector text (free), confirmed on the tool page and saved as scope.json. A run with the confirmed scope
/// reads only those rows and set boxes (allow-list prompts v4, row-band tiles), checks the scope locally when the scope
/// lines are text, and lists what it left out on an "Out of scope" sheet.
/// </summary>
public sealed partial class DoorScheduleTool : IScopeAware
{
    public ScopeDomain ScopeDomain => ScopeDomain.Doors;

    public Task<ScopeProposal?> ProposeScopeAsync(CostEstimateContext ctx, CancellationToken ct = default) => Task.Run(async () =>
    {
        if (!ctx.Inputs.TryGetValue(InputPdf, out var pdfPath) || !File.Exists(pdfPath)) return (ScopeProposal?)null;
        using var doc = pdf.Open(pdfPath);
        await doc.PrefetchAsync(ct).ConfigureAwait(false);
        var pages = DoorSheetFinder.FindScheduleSheets(doc, ct).Where(s => s.Use).Select(s => s.PageIndex).ToList();
        var inv = ScheduleInventory.ForDoors(doc, pages);
        ctx.Inputs.TryGetValue(InputScope, out var narrative);
        var fromNarrative = ScopeBuilder.FromNarrative(excel, narrative, ctx.Project);
        var p = ScopeBuilder.Propose(ScopeDomain.Doors, ScopeStore.Load(ctx.Project), fromNarrative, inv);
        if (pages.Count == 0) p.Notes.Add("No door schedule sheet was found in the PDF.");
        if (!string.IsNullOrWhiteSpace(narrative) && fromNarrative is null && IsNarrative(narrative))
            p.Notes.Add("The narrative's columns need a question first, so it was not read here; the run asks it.");
        return p;
    }, ct);

    private static bool IsNarrative(string path) => Path.GetExtension(path).ToLowerInvariant() is ".xlsx" or ".xlsm";

    /// <summary>Scope lines that are images (a screenshot, a PDF) need Claude to read them; a narrative is text.</summary>
    private static bool ScopeNeedsReading(string? path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path) && Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".pdf";

    /// <summary>The scoped plan of a run: the confirmed scope, the schedule inventory and the allow-lists (null = not scoped).</summary>
    internal sealed class ScopedRun
    {
        public required ProjectScope Scope { get; init; }
        public required ScheduleInventory Inventory { get; init; }
        public IReadOnlySet<string>? Doors { get; init; }
        public IReadOnlySet<string>? Sets { get; init; }

        public static ScopedRun? For(CostEstimateContext ctx, IPdfDocument doc, IEnumerable<int> pages) =>
            ScopeOptions.Confirmed(ctx.Project, ctx.Options, ScopeDomain.Doors) is { } s ? Build(s, doc, pages) : null;

        public static ScopedRun? For(ToolRunContext ctx, IPdfDocument doc, IEnumerable<int> pages) =>
            ScopeOptions.Confirmed(ctx.Project, ctx.Options, ScopeDomain.Doors) is { } s ? Build(s, doc, pages) : null;

        private static ScopedRun Build(ProjectScope s, IPdfDocument doc, IEnumerable<int> pages)
        {
            var doors = s.InScope(ScopeKind.Door);
            var sets = s.InScope(ScopeKind.HardwareSet);
            return new ScopedRun
            {
                Scope = s,
                Inventory = ScheduleInventory.ForDoors(doc, pages),
                Doors = doors.Count > 0 ? doors : null,
                Sets = sets.Count > 0 ? sets : null,
            };
        }

        /// <summary>The door schedule areas to send for one sheet and its allow-list (null allow = read everything).</summary>
        public (ScopedAreas Areas, IReadOnlyCollection<string>? Allow) DoorAreas(IPdfDocument doc, int page, string sheet)
        {
            var area = ScheduleTiler.AreaFor(doc, page, ScheduleArea.Doors);
            if (Doors is null) return (new ScopedAreas([area], false, "no doors in the scope", []), null);
            var allow = ScopeBuilder.AllowOnSheet(Doors, Inventory.Doors, sheet);
            return (allow.Count == 0 ? new ScopedAreas([], false, "no in-scope doors on this sheet", []) : ScheduleRows.Bands(doc, page, area, ScheduleRows.IsDoorTag, allow), allow);
        }

        public (ScopedAreas Areas, IReadOnlyCollection<string>? Allow) SetAreas(IPdfDocument doc, int page, string sheet)
        {
            var area = ScheduleTiler.AreaFor(doc, page, ScheduleArea.HardwareSets);
            if (Sets is null) return (new ScopedAreas([area], false, "no sets in the scope", []), null);
            var allow = ScopeBuilder.AllowOnSheet(Sets, Inventory.Sets, sheet);
            return (allow.Count == 0 ? new ScopedAreas([], false, "no in-scope sets on this sheet", []) : ScheduleRows.SetAreas(doc, page, area, allow), allow);
        }
    }

    /// <summary>
    /// The scope check without Claude: the confirmed scope already says which openings and sets are Edge's, so the
    /// comparison is local: in-scope doors and sets that weren't read, and the narrative's opening count against the
    /// openings read. (Item counts inside the set boxes and added-scope items are only checked by the Claude step,
    /// which runs when the scope lines are images.)
    /// </summary>
    internal static ScopeCheck LocalScopeCheck(DoorWorking w, ProjectScope scope)
    {
        var mismatches = new List<ScopeMismatch>();
        var read = w.Data.Doors.Select(d => ProjectScope.Normalize(ScopeKind.Door, d.Door)).ToHashSet();
        foreach (var d in scope.InScope(ScopeKind.Door).Where(d => !read.Contains(d)).Order(KeyOrder.Instance))
            mismatches.Add(new ScopeMismatch($"Door {d}", "0", "1", "", "", "in Edge's scope, not read on the schedule"));
        var sets = w.Data.Sets.Where(s => s.Set is not null).Select(s => ProjectScope.Normalize(ScopeKind.HardwareSet, s.Set!)).ToHashSet();
        foreach (var s in scope.InScope(ScopeKind.HardwareSet).Where(s => !sets.Contains(s)).Order(KeyOrder.Instance))
            mismatches.Add(new ScopeMismatch($"Set #{s}", "0", "1", "", "", "in Edge's scope, not read on the schedule"));
        if (scope.CountOf(ScopeKind.Door) is { } n && n != w.Data.Doors.Count)
            mismatches.Add(new ScopeMismatch("Openings", w.Data.Doors.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                n.ToString(System.Globalization.CultureInfo.InvariantCulture), "", "", "the narrative's opening count"));
        return new ScopeCheck([], mismatches, [], [], ["checked locally against the confirmed scope"]);
    }

    /// <summary>The schedule's doors / sets outside the allow-lists and the in-scope ones it doesn't show.</summary>
    internal static List<OutOfScopeEntry> OutOfScopeEntries(ScopedRun s)
    {
        var kinds = new HashSet<string>();
        if (s.Doors is not null) kinds.Add(OutOfScope.KindLabel(ScopeKind.Door));
        if (s.Sets is not null) kinds.Add(OutOfScope.KindLabel(ScopeKind.HardwareSet));
        return OutOfScope.From(ScopeBuilder.Against(ScopeDomain.Doors, s.Scope, s.Inventory)).Where(e => kinds.Contains(e.Kind)).ToList();
    }

    /// <summary>
    /// Openings and sets read that the scope leaves out are taken out of the workbook and listed instead; the doors whose
    /// set is out of scope are flagged. Returns the extra out-of-scope entries.
    /// </summary>
    internal static List<OutOfScopeEntry> ApplyScope(DoorWorking w, ScopedRun s)
    {
        var extra = new List<OutOfScopeEntry>();
        if (s.Doors is { } doors)
            foreach (var d in w.Data.Doors.Where(d => !doors.Contains(ProjectScope.Normalize(ScopeKind.Door, d.Door))).ToList())
            {
                w.Data.Doors.Remove(d);
                if (!s.Inventory.Doors.ContainsKey(ProjectScope.Normalize(ScopeKind.Door, d.Door)))
                    extra.Add(new OutOfScopeEntry(OutOfScope.NotInScopeGroup, "Door", d.Door, "", "read from the schedule, not in Edge's scope"));
            }
        if (s.Sets is { } sets)
        {
            foreach (var b in w.Data.Sets.Where(b => b.Set is not null && !sets.Contains(ProjectScope.Normalize(ScopeKind.HardwareSet, b.Set!))).ToList())
            {
                w.Data.Sets.Remove(b);
                if (!s.Inventory.Sets.ContainsKey(ProjectScope.Normalize(ScopeKind.HardwareSet, b.Set!)))
                    extra.Add(new OutOfScopeEntry(OutOfScope.NotInScopeGroup, "Hardware set", b.Set!, "", "read from the schedule, not in Edge's scope"));
            }
            foreach (var d in w.Data.Doors.Where(d => d.Hw.Length > 0 && d.Hw.StartsWith('#') && !sets.Contains(ProjectScope.Normalize(ScopeKind.HardwareSet, d.Hw))))
                w.Flag(d.Door, $"set {d.Hw} is not in the confirmed scope, so its hardware was not read");
        }
        return extra;
    }
}
