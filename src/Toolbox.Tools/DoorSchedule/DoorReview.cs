using System.Globalization;
using Toolbox.Documents.Excel;

namespace Toolbox.Tools.DoorSchedule;

/// <summary>The review gate tables (Openings, Hardware sets, Rough openings) and the way back to workbook data.</summary>
public static class DoorReview
{
    public const string OpeningsTitle = "Openings";
    public const string HardwareTitle = "Hardware sets";
    public const string RoughTitle = "Rough openings";

    public static readonly IReadOnlyList<string> OpeningColumns =
        ["Door", "Unit", "Unit Type", "Level", "Area", "Location", "Width", "Height", "Handing", "Description", "Slabs", "Thickness", "Rating", "HW Set", "Frame", "Notes"];
    public static readonly IReadOnlyList<string> HardwareColumns = ["Set", "Title", "Subtitle", "Qty", "Desc", "Catalog", "Finish", "Mfr", "Note"];
    public static readonly IReadOnlyList<string> RoughColumns = ["Desc", "Width", "Height", "RO Width", "RO Height", "Notes"];

    public static IReadOnlyList<ReviewTable> ToTables(DoorWorking w)
    {
        var d = w.Data;
        var setNames = new HashSet<string>(d.Sets.Where(s => s.Set is not null).Select(s => s.Set!), StringComparer.Ordinal);

        var openings = new ReviewTable
        {
            Title = OpeningsTitle,
            Columns = OpeningColumns,
            ReadOnlyColumns = ["Door"],
            Rows = d.Doors.Select(x => new Dictionary<string, string>
            {
                ["Door"] = x.Door, ["Unit"] = x.Unit, ["Unit Type"] = x.UnitType, ["Level"] = x.Level, ["Area"] = x.Area, ["Location"] = x.Location,
                ["Width"] = x.Width, ["Height"] = x.Height, ["Handing"] = x.Handing, ["Description"] = x.Description,
                ["Slabs"] = x.Slabs.ToString(CultureInfo.InvariantCulture), ["Thickness"] = x.Thickness, ["Rating"] = x.Rating, ["HW Set"] = x.Hw,
                ["Frame"] = x.Frame, ["Notes"] = x.Notes,
            }).ToList(),
        };
        for (int i = 0; i < d.Doors.Count; i++)
        {
            var x = d.Doors[i];
            var flags = new List<string>(w.Flags.GetValueOrDefault(x.Door) ?? []);
            if (x.Location.Length > DoorScheduleWorkbookWriter.MaxLocation) flags.Add($"location over {DoorScheduleWorkbookWriter.MaxLocation} characters (clips)");
            if (x.Notes.Length > DoorScheduleWorkbookWriter.MaxNote) flags.Add($"note over {DoorScheduleWorkbookWriter.MaxNote} characters");
            if (!setNames.Contains(x.Hw)) flags.Add($"hardware set \"{x.Hw}\" has no set block");
            if (!DoorScheduleLogic.IsHanding(x.Handing)) flags.Add("handing not known (VIF)");
            if (DoorScheduleMath.ToInches(x.Width) is null || DoorScheduleMath.ToInches(x.Height) is null) flags.Add("size is not feet-inches");
            if (flags.Count > 0) openings.Flags[i] = string.Join("; ", flags.Distinct());
        }

        var hw = new ReviewTable { Title = HardwareTitle, Columns = HardwareColumns, Rows = [] };
        foreach (var s in d.Sets.Concat(d.ExtraBlocks.Select(b => b with { Set = null })))
        {
            int openingsOfSet = s.Set is null ? -1 : d.Doors.Count(x => x.Hw == s.Set);
            var items = s.Items.Count > 0 ? s.Items : [new HardwareItem()];
            foreach (var it in items)
            {
                var flags = new List<string>();
                if (it.Desc.Length > DoorScheduleWorkbookWriter.MaxItemDesc) flags.Add($"description over {DoorScheduleWorkbookWriter.MaxItemDesc} characters (clips)");
                if (it.Note.Length > DoorScheduleWorkbookWriter.MaxNote) flags.Add($"note over {DoorScheduleWorkbookWriter.MaxNote} characters (clips)");
                if (s.Set is not null && it.Desc.Length > 0 && !double.TryParse(it.Qty, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
                    flags.Add("qty is not a number (left out of the totals)");
                if (openingsOfSet == 0) flags.Add("no opening uses this set");
                if (s.Set is not null && w.Tallies.TryGetValue(s.Set, out var t) && t != openingsOfSet) flags.Add($"sheet tally x{t} vs {openingsOfSet} openings");
                if (it.Note.StartsWith("ADDED SCOPE", StringComparison.OrdinalIgnoreCase)) flags.Add("added scope");
                if (flags.Count > 0) hw.Flags[hw.Rows.Count] = string.Join("; ", flags);
                hw.Rows.Add(new Dictionary<string, string>
                {
                    ["Set"] = s.Set ?? "", ["Title"] = s.Title, ["Subtitle"] = s.Subtitle, ["Qty"] = it.Qty, ["Desc"] = it.Desc,
                    ["Catalog"] = it.Catalog, ["Finish"] = it.Finish, ["Mfr"] = it.Mfr, ["Note"] = it.Note,
                });
            }
        }

        var ros = d.RoughOpenings is { Count: > 0 } r ? r : DoorScheduleMath.DeriveRoughOpenings(d.Doors);
        var rough = new ReviewTable
        {
            Title = RoughTitle,
            Columns = RoughColumns,
            Rows = ros.Select(x => new Dictionary<string, string>
            {
                ["Desc"] = x.Desc, ["Width"] = x.Width, ["Height"] = x.Height, ["RO Width"] = x.RoWidth, ["RO Height"] = x.RoHeight, ["Notes"] = x.Notes,
            }).ToList(),
        };
        if (ros.Count > DoorScheduleWorkbookWriter.MaxRoughOpenings)
            for (int i = DoorScheduleWorkbookWriter.MaxRoughOpenings; i < ros.Count; i++) rough.Flags[i] = "the sheet holds 12 rows; this one is left off";
        return [openings, hw, rough];
    }

    /// <summary>Workbook data from the (possibly edited) tables. Rough openings follow the doors unless the user edited them.</summary>
    public static DoorScheduleData FromTables(IReadOnlyList<ReviewTable> tables, DoorScheduleData original)
    {
        static string V(Dictionary<string, string> r, string c) => r.TryGetValue(c, out var v) ? (v ?? "").Trim() : "";
        var data = new DoorScheduleData { Project = original.Project, Date = original.Date };

        var ot = tables.FirstOrDefault(t => t.Title == OpeningsTitle);
        data.Doors = ot is null ? [.. original.Doors] : ot.Rows.Where(r => V(r, "Door").Length > 0).Select(r => new DoorOpening
        {
            Door = V(r, "Door"), Unit = V(r, "Unit"), UnitType = V(r, "Unit Type"), Level = V(r, "Level"), Area = V(r, "Area"), Location = V(r, "Location"),
            Width = V(r, "Width"), Height = V(r, "Height"), Handing = V(r, "Handing"), Description = V(r, "Description"),
            Slabs = int.TryParse(V(r, "Slabs"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && s > 0 ? s : 1,
            Thickness = V(r, "Thickness"), Rating = V(r, "Rating"), Hw = DoorScheduleMath.NormalizeSet(V(r, "HW Set")) ?? V(r, "HW Set"),
            Frame = V(r, "Frame"), Notes = V(r, "Notes"),
        }).ToList();

        var ht = tables.FirstOrDefault(t => t.Title == HardwareTitle);
        if (ht is null) { data.Sets = [.. original.Sets]; data.ExtraBlocks = [.. original.ExtraBlocks]; }
        else
        {
            HardwareSetBlock? current = null;
            foreach (var r in ht.Rows)
            {
                var set = V(r, "Set");
                var key = set.Length > 0 ? DoorScheduleMath.NormalizeSet(set) ?? set : null;
                var title = V(r, "Title");
                bool same = current is not null && current.Set == key && (key is not null || current.Title == title);
                if (!same)
                {
                    var existing = key is not null ? data.Sets.FirstOrDefault(b => b.Set == key) : null;
                    if (existing is not null) current = existing;
                    else
                    {
                        current = new HardwareSetBlock { Set = key, Title = title.Length > 0 ? title : key is not null ? $"HARDWARE SET {key}" : "", Subtitle = V(r, "Subtitle") };
                        (key is not null ? data.Sets : data.ExtraBlocks).Add(current);
                    }
                }
                if (V(r, "Desc").Length == 0 && V(r, "Qty").Length == 0) continue;
                current!.Items.Add(new HardwareItem
                {
                    Qty = V(r, "Qty"), Desc = V(r, "Desc"), Catalog = V(r, "Catalog"), Finish = V(r, "Finish"), Mfr = V(r, "Mfr"), Note = V(r, "Note"),
                });
            }
        }

        var rt = tables.FirstOrDefault(t => t.Title == RoughTitle);
        if (rt is not null)
        {
            var edited = rt.Rows.Select(r => new RoughOpening
            {
                Desc = V(r, "Desc"), Width = V(r, "Width"), Height = V(r, "Height"), RoWidth = V(r, "RO Width"), RoHeight = V(r, "RO Height"), Notes = V(r, "Notes"),
            }).Where(x => x.Desc.Length + x.Width.Length + x.Height.Length > 0).ToList();
            var shown = original.RoughOpenings is { Count: > 0 } o ? o : DoorScheduleMath.DeriveRoughOpenings(original.Doors);
            data.RoughOpenings = edited.SequenceEqual(shown) ? original.RoughOpenings : edited;
        }
        else data.RoughOpenings = original.RoughOpenings;
        return data;
    }
}
