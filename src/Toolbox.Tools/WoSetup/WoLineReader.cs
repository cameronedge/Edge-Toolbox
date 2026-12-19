using System.Text.RegularExpressions;
using Toolbox.Documents;
using Toolbox.Tools.Narrative;

namespace Toolbox.Tools.WoSetup;

/// <summary>
/// Reads every scope row of the narrative (assigned or not) through the confirmed column map. Only the WO, description,
/// drawing reference, area, scope code, unit and quantity columns are requested; pricing columns (J, O+ and anything the
/// guard excluded) and the furnished/installed columns are never requested.
/// </summary>
public static partial class WoLineReader
{
    private static readonly NarrativeRole[] Roles =
    [
        NarrativeRole.WorkOrder, NarrativeRole.Description, NarrativeRole.FloorPlan, NarrativeRole.Elevation,
        NarrativeRole.Area, NarrativeRole.ScopeCode, NarrativeRole.UnitOfMeasure, NarrativeRole.Quantity,
    ];

    /// <summary>The notes block under the scope ("Notes: Clarifications/Specific Inclusions and Exclusions") ends the scope area.</summary>
    [GeneratedRegex(@"^\s*NOTES\b|CLARIFICATIONS|^\s*PROJECT\s+SPECIFIC\s+EXCLUSIONS", RegexOptions.IgnoreCase)]
    private static partial Regex ScopeEndRx();

    public static (List<WoLine> Lines, List<string> Warnings) Read(IExcelService excel, string path, NarrativeColumnMap map)
    {
        foreach (var r in NarrativeLayout.Required)
            if (map.Col(r) is null) throw new NarrativeLayoutException(NarrativeReader.MissingMessage([r]));
        var cols = Roles.Select(map.Col).OfType<string>().Distinct().ToList();
        foreach (var c in cols)
            if (map.IsExcludedForPricing(c)) throw new NarrativeLayoutException($"Column {c} is a pricing column and can't be read.");

        var rows = excel.ReadRows(path, NarrativeReader.NarrativeSheet, cols, map.DataStartRow);
        var blank = map.BlankCells.ToDictionary(kv => kv.Key, kv => kv.Value.Select(x => x.ToString()).ToHashSet(), StringComparer.Ordinal);
        string V(IReadOnlyDictionary<string, string> r, NarrativeRole role) =>
            map.Col(role) is { } c && r.TryGetValue(c, out var v)
            && !(blank.TryGetValue(c, out var b) && b.Contains(r.GetValueOrDefault("#") ?? "")) ? v.Trim() : "";

        var lines = new List<WoLine>();
        var warnings = new List<string>();
        string section = "", region = "";
        bool lastWasHeading = false;
        foreach (var r in rows)
        {
            if (!int.TryParse(r.GetValueOrDefault("#"), out var row)) continue;
            var a = V(r, NarrativeRole.WorkOrder);
            var c = V(r, NarrativeRole.Description);
            var fp = V(r, NarrativeRole.FloorPlan);
            var el = V(r, NarrativeRole.Elevation);
            var area = V(r, NarrativeRole.Area);
            var code = V(r, NarrativeRole.ScopeCode);
            var uom = V(r, NarrativeRole.UnitOfMeasure);
            var qty = V(r, NarrativeRole.Quantity);

            if (NarrativeLayout.IsWoHeader(a) || NarrativeLayout.RoleOf(fp) == NarrativeRole.FloorPlan) continue; // a repeated title row
            if (c.Length > 0 && ScopeEndRx().IsMatch(c)) break;
            bool heading = c.Length > 0 && code.Length == 0 && uom.Length == 0 && qty.Length == 0 && fp.Length == 0 && el.Length == 0;
            if (heading)
            {
                region = lastWasHeading ? section : (lines.Count == 0 ? "" : region);
                section = c;
                lines.Add(new WoLine(row, true, c, c, region, area, "", "", "", "", "", a));
                lastWasHeading = true;
                continue;
            }
            bool scope = c.Length > 0 || code.Length > 0 || qty.Length > 0;
            if (!scope) continue; // empty row, or refs only
            lastWasHeading = false;
            lines.Add(new WoLine(row, false, c, section, region, area, code, uom, qty, fp, el, a));
        }
        if (lines.Count == 0) warnings.Add("No scope lines were found under the narrative's column titles.");
        return (lines, warnings);
    }
}
