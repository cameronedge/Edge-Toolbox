using System.Globalization;
using System.Text.RegularExpressions;
using Toolbox.Documents.Excel;

namespace Toolbox.Tools.DoorSchedule;

/// <summary>The door schedule as the pipeline carries it between stages: the workbook data plus per-door review flags.</summary>
public sealed class DoorWorking
{
    public required DoorScheduleData Data { get; init; }
    /// <summary>Door -> hardware set exactly as the arch schedule wrote it.</summary>
    public Dictionary<string, string> RawSets { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Door -> flags shown at the review gate.</summary>
    public Dictionary<string, List<string>> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Set ("#2") -> the sheet's own tally ("x16").</summary>
    public Dictionary<string, int> Tallies { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> InferredHanding { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> GeneralNotes { get; } = [];
    public List<string> ReviewerNotes { get; } = [];

    public void Flag(string door, string flag)
    {
        if (!Flags.TryGetValue(door, out var l)) Flags[door] = l = [];
        if (!l.Contains(flag)) l.Add(flag);
    }

    public void ReplaceDoor(DoorOpening old, DoorOpening now)
    {
        var i = Data.Doors.IndexOf(old);
        if (i >= 0) Data.Doors[i] = now;
    }
}

/// <summary>Pure steps of the door schedule pipeline (no I/O, no Claude), kept separate so they can be tested.</summary>
public static partial class DoorScheduleLogic
{
    public const double LowConfidence = 0.6;
    public const string AddedScopePrefix = "ADDED SCOPE - NOT ALLOWED BY EDGE";

    [GeneratedRegex(@"^(LH|RH|LHR|RHR)(\s*/\s*(LH|RH|LHR|RHR))?$", RegexOptions.IgnoreCase)]
    private static partial Regex HandingRx();

    public static bool IsHanding(string? s) => s is not null && HandingRx().IsMatch(s.Trim());

    public static string NormalizeHanding(string s)
    {
        var m = HandingRx().Match(s.Trim());
        return !m.Success ? s.Trim() : m.Groups[3].Success ? $"{m.Groups[1].Value.ToUpperInvariant()} / {m.Groups[3].Value.ToUpperInvariant()}" : m.Groups[1].Value.ToUpperInvariant();
    }

    /// <summary>Builds the working schedule from the extractions (several sheets merge; a door read twice keeps its most confident row).</summary>
    public static DoorWorking Assemble(string project, string date, IEnumerable<DoorScheduleExtraction> doors, IEnumerable<HardwareSetsExtraction> sets)
    {
        var w = new DoorWorking { Data = new DoorScheduleData { Project = project, Date = date } };
        var all = doors.ToList();
        var order = new List<string>();
        var best = new Dictionary<string, ExtractedDoor>(StringComparer.OrdinalIgnoreCase);
        foreach (var x in all)
        {
            w.GeneralNotes.AddRange(x.GeneralNotes);
            w.ReviewerNotes.AddRange(x.ReviewerNotes.Select(n => (x.Sheet is { Length: > 0 } s ? s + ": " : "") + n));
            foreach (var d in x.Doors.Where(d => d.Door.Trim().Length > 0))
            {
                var tag = d.Door.Trim().ToUpperInvariant();
                if (!best.TryGetValue(tag, out var prev)) { order.Add(tag); best[tag] = d; }
                else if (d.Confidence > prev.Confidence) best[tag] = d;
            }
        }
        foreach (var tag in order)
        {
            var d = best[tag];
            var raw = d.HardwareSet.Trim();
            var hw = DoorScheduleMath.NormalizeSet(raw) ?? raw.ToUpperInvariant();
            w.RawSets[tag] = raw;
            w.Data.Doors.Add(new DoorOpening
            {
                Unit = d.Unit.Trim(), UnitType = d.UnitType.Trim(), Level = d.Level.Trim(), Area = d.Area.Trim(), Door = tag,
                Location = d.Location.Trim(), Width = d.Width.Trim(), Height = d.Height.Trim(),
                Handing = IsHanding(d.Handing) ? NormalizeHanding(d.Handing) : "",
                Description = d.Description.Trim(), Slabs = Math.Max(1, d.Slabs), Thickness = d.Thickness.Trim(),
                Rating = d.Rating.Trim().Length == 0 ? "N/A" : d.Rating.Trim(), Hw = hw, Frame = d.Frame.Trim(), Notes = d.Comments.Trim(),
            });
            if (d.Confidence < LowConfidence) w.Flag(tag, $"low read confidence ({d.Confidence:0.00}); check against the sheet");
        }

        foreach (var x in sets)
        {
            w.GeneralNotes.AddRange(x.GeneralNotes);
            w.ReviewerNotes.AddRange(x.ReviewerNotes);
            foreach (var s in x.Sets)
            {
                var set = DoorScheduleMath.NormalizeSet(s.Number ?? "") ?? DoorScheduleMath.NormalizeSet(s.Label) ?? s.Label.Trim().ToUpperInvariant();
                if (w.Data.Sets.Any(e => e.Set == set)) { w.ReviewerNotes.Add($"Hardware set {set} was read twice; the first copy is kept."); continue; }
                w.Data.Sets.Add(new HardwareSetBlock
                {
                    Set = set,
                    Title = set.StartsWith('#') ? $"HARDWARE SET {set}" : s.Label.Trim().ToUpperInvariant(),
                    Subtitle = s.Subtitle.Trim(),
                    Items = s.Items.Select(ToItem).ToList(),
                });
                if (s.SheetTally is { } t) w.Tallies[set] = t;
            }
            foreach (var b in x.ExtraBlocks)
                w.Data.ExtraBlocks.Add(new HardwareSetBlock { Title = b.Title.Trim(), Subtitle = b.Subtitle.Trim(), Items = b.Items.Select(ToItem).ToList() });
        }
        w.Data.Sets.Sort((a, b) => SetOrder(a.Set).CompareTo(SetOrder(b.Set)));
        return w;
    }

    private static HardwareItem ToItem(ExtractedItem i) => new()
    {
        Qty = i.Qty.Trim(), Desc = i.Desc.Trim(), Catalog = i.Catalog.Trim(), Finish = i.Finish.Trim(), Mfr = i.Mfr.Trim(), Note = i.Note.Trim(),
    };

    private static (int, string) SetOrder(string? set) =>
        set is not null && set.StartsWith('#') && int.TryParse(Regex.Match(set, @"\d+").Value, out var n) ? (n, set) : (int.MaxValue, set ?? "");

    // ------------------------------------------------------------------ named sets

    /// <summary>Hardware sets named in words ("PASSAGE SET") -> the doors that use them.</summary>
    public static IReadOnlyDictionary<string, List<string>> NamedSets(DoorWorking w) =>
        w.Data.Doors.Where(d => !d.Hw.StartsWith('#') && d.Hw.Length > 0 && !w.Data.Sets.Any(s => s.Set == d.Hw))
            .GroupBy(d => d.Hw, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(d => d.Door).ToList(), StringComparer.OrdinalIgnoreCase);

    /// <summary>The numbered set whose title / subtitle shares the named set's function word ("PASSAGE SET" -> set "(PASSAGE)").</summary>
    public static HardwareSetBlock? SuggestSet(DoorWorking w, string named)
    {
        var words = Regex.Matches(named.ToUpperInvariant(), "[A-Z]{3,}").Select(m => m.Value)
            .Where(x => x is not "SET" and not "HARDWARE" and not "DOOR" and not "HDW").ToList();
        if (words.Count == 0) return null;
        return w.Data.Sets.Where(s => s.Set?.StartsWith('#') == true)
            .FirstOrDefault(s => words.Any(x => Regex.IsMatch((s.Title + " " + s.Subtitle).ToUpperInvariant(), $@"\b{x}\b")));
    }

    public static void MapNamedSet(DoorWorking w, string named, string set)
    {
        foreach (var d in w.Data.Doors.Where(d => d.Hw.Equals(named, StringComparison.OrdinalIgnoreCase)).ToList())
            w.ReplaceDoor(d, d with { Hw = set, Notes = Join($"Arch set = {w.RawSets.GetValueOrDefault(d.Door, named)}; carried as Set {set}", d.Notes) });
    }

    // ------------------------------------------------------------------ scope

    /// <summary>Doors that look like separately scoped assemblies: a frame that isn't wood (HM) or a pair with a rating.</summary>
    public static IReadOnlyList<(string Door, string Reason)> SeparateAssemblies(DoorWorking w, ScopeCheck scope)
    {
        var list = new List<(string, string)>();
        foreach (var s in scope.SeparateAssemblies)
            if (w.Data.Doors.Any(d => d.Door.Equals(s.Door.Trim(), StringComparison.OrdinalIgnoreCase))) list.Add((s.Door.Trim().ToUpperInvariant(), s.Reason.Trim()));
        foreach (var d in w.Data.Doors)
        {
            if (list.Any(l => l.Item1 == d.Door)) continue;
            var kind = DoorScheduleMath.FrameKind(d.Frame);
            bool rated = d.Rating.Length > 0 && !d.Rating.Equals("N/A", StringComparison.OrdinalIgnoreCase);
            if (kind.Length > 0 && !DoorScheduleMath.IsWoodFrame(d.Frame))
                list.Add((d.Door, $"{kind} frame{(d.Slabs > 1 ? $", ({d.Slabs}) leaves" : "")}{(rated ? ", " + d.Rating : "")}"));
            else if (d.Slabs > 1 && rated)
                list.Add((d.Door, $"rated pair ({d.Rating})"));
        }
        return list;
    }

    /// <summary>The schedule's set counts vs the sheet's own tallies.</summary>
    public static List<ScopeMismatch> TallyMismatches(DoorWorking w)
    {
        var list = new List<ScopeMismatch>();
        foreach (var (set, tally) in w.Tallies)
        {
            int n = w.Data.Doors.Count(d => d.Hw == set);
            if (n != tally) list.Add(new ScopeMismatch($"Set {set} openings", n.ToString(CultureInfo.InvariantCulture), "", tally.ToString(CultureInfo.InvariantCulture), "",
                "the schedule and the sheet's set tally disagree"));
        }
        return list;
    }

    /// <summary>Marks the hardware items (or doors) Edge's scope doesn't allow: "ADDED SCOPE - NOT ALLOWED BY EDGE (Scope U-06)".</summary>
    public static int MarkAddedScope(DoorWorking w, IEnumerable<AddedScope> added)
    {
        int n = 0;
        foreach (var a in added)
        {
            var note = $"{AddedScopePrefix}{(a.ScopeCode.Trim().Length > 0 ? $" (Scope {a.ScopeCode.Trim()})" : "")}";
            var sets = a.Set is null ? w.Data.Sets : w.Data.Sets.Where(s => s.Set == (DoorScheduleMath.NormalizeSet(a.Set) ?? a.Set));
            foreach (var s in sets)
                for (int i = 0; i < s.Items.Count; i++)
                    if (s.Items[i].Desc.Equals(a.ItemDesc.Trim(), StringComparison.OrdinalIgnoreCase) && !s.Items[i].Note.StartsWith("ADDED SCOPE", StringComparison.OrdinalIgnoreCase))
                    {
                        s.Items[i] = s.Items[i] with { Note = Join(note, s.Items[i].Note) };
                        n++;
                    }
            var door = w.Data.Doors.FirstOrDefault(d => d.Door.Equals(a.ItemDesc.Trim(), StringComparison.OrdinalIgnoreCase));
            if (door is not null && !door.Notes.Contains("ADDED SCOPE", StringComparison.OrdinalIgnoreCase))
            {
                w.ReplaceDoor(door, door with { Notes = Join(note, door.Notes) });
                n++;
            }
        }
        return n;
    }

    /// <summary>Summary of the schedule sent with the scope lines: types, sets, item totals and tallies.</summary>
    public static object ScheduleSummary(DoorWorking w)
    {
        var d = w.Data;
        var openings = d.Sets.Where(s => s.Set is not null).ToDictionary(s => s.Set!, s => d.Doors.Count(x => x.Hw == s.Set));
        return new
        {
            openings = d.Doors.Count,
            slabs = d.Doors.Sum(x => x.Slabs),
            door_types = DoorScheduleMath.Types(d.Doors).Select(t => new
            {
                width = t.Width, height = t.Height, set = t.Hw, rating = t.Rating, frame = DoorScheduleMath.FrameKind(t.Frame), description = t.Description,
                openings = d.Doors.Count(x => DoorScheduleMath.SameType(x, t)), slabs = d.Doors.Where(x => DoorScheduleMath.SameType(x, t)).Sum(x => x.Slabs),
            }),
            frames = d.Doors.GroupBy(x => DoorScheduleMath.FrameKind(x.Frame)).Select(g => new { frame = g.Key, openings = g.Count() }),
            sets = d.Sets.Select(s => new
            {
                set = s.Set, subtitle = s.Subtitle, openings = s.Set is null ? 0 : openings.GetValueOrDefault(s.Set),
                sheet_tally = s.Set is not null && w.Tallies.TryGetValue(s.Set, out var t) ? t : (int?)null,
                items = s.Items.Select(i => new { qty_per_opening = i.Qty, desc = i.Desc, catalog = i.Catalog, total = Total(i.Qty, s.Set is null ? 0 : openings.GetValueOrDefault(s.Set)) }),
            }),
            doors_by_set_named_in_words = NamedSets(w),
            general_notes = w.GeneralNotes,
        };
    }

    private static string Total(string qty, int openings) =>
        double.TryParse(qty, NumberStyles.Number, CultureInfo.InvariantCulture, out var q) ? (q * openings).ToString(CultureInfo.InvariantCulture) : qty;

    // ------------------------------------------------------------------ handing

    /// <summary>The side to stand on for the BHMA handing of a door, from its location.</summary>
    public static string SecureSide(string location)
    {
        var l = location.ToUpperInvariant();
        if (l.Contains("TOILET") || l.Contains("WC")) return "the vestibule side (outside the toilet room)";
        if (l.Contains("BATH")) return "the bedroom side (outside the bathroom)";
        if (l.Contains("BEDROOM")) return "the living room / corridor side (outside the bedroom)";
        if (l.Contains("CLOSET") || l.Contains("CLO")) return "the room side (outside the closet)";
        if (l.Contains("ENTRY") || l.Contains("UNIT")) return "the corridor side";
        if (l.Contains("COMM")) return "the lower-numbered unit's side";
        return "the more public side (the side the door is approached from)";
    }

    /// <summary>
    /// Stacked units: a door whose handing couldn't be read takes the handing of the same door one floor down (or up),
    /// e.g. 303A from 203A. Returns the doors that were inferred.
    /// </summary>
    public static List<string> InferStacked(DoorWorking w)
    {
        var done = new List<string>();
        var byTag = w.Data.Doors.ToDictionary(d => d.Door, StringComparer.OrdinalIgnoreCase);
        foreach (var d in w.Data.Doors.ToList())
        {
            if (IsHanding(d.Handing)) continue;
            var m = Regex.Match(d.Door, @"^(?<p>[A-Z]*)(?<n>\d{3,4})(?<s>[A-Z]*)$", RegexOptions.IgnoreCase);
            if (!m.Success) continue;
            int n = int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture);
            foreach (var delta in new[] { -100, 100, -200, 200, -300, 300 })
            {
                var other = $"{m.Groups["p"].Value}{n + delta}{m.Groups["s"].Value}";
                if (!byTag.TryGetValue(other, out var o) || !IsHanding(o.Handing) || w.InferredHanding.Contains(o.Door)) continue;
                if (o.Width != d.Width || o.Location != d.Location) continue;
                var level = o.Level.Length > 0 ? o.Level : "L" + ((n + delta) / 100);
                var now = d with { Handing = o.Handing, Notes = Join($"Handing per {level} stack (tag not read on the plans)", d.Notes) };
                w.ReplaceDoor(d, now);
                byTag[d.Door] = now;
                w.InferredHanding.Add(d.Door);
                w.Flag(d.Door, $"handing inferred from the {level} stack ({o.Door})");
                done.Add(d.Door);
                break;
            }
        }
        return done;
    }

    public static string Join(string first, string? rest) =>
        string.IsNullOrWhiteSpace(rest) ? first : string.IsNullOrWhiteSpace(first) ? rest.Trim() :
        rest.Contains(first, StringComparison.OrdinalIgnoreCase) ? rest.Trim() : $"{first}; {rest.Trim()}";
}
