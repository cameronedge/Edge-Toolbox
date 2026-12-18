using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Toolbox.Core;

namespace Toolbox.Documents.Excel;

public sealed record MaterialRow(string Tag, string Desc);

/// <summary>
/// Hardware row. Qty (col B) and MAT'L # (col E) are the user's own columns: the pipeline never fills them, but values
/// read from an existing list are carried here so a rewrite keeps them.
/// </summary>
public sealed record HardwareRow(string Tag, string Um, string Desc, string Qty = "", string MatlNo = "");

public sealed record MaterialsList(IReadOnlyList<MaterialRow> Materials, IReadOnlyList<HardwareRow> Hardware);

public sealed record HouseRuleWarning(string Sheet, string Tag, string Message);

public sealed record MaterialsWriteResult(string Path, IReadOnlyList<HouseRuleWarning> Warnings, int MaterialRows, int HardwareRows);

/// <summary>
/// The house-rule guard rails of millwork-materials-list\scripts\write-materials.ps1, in C#,
/// switched by the project's <see cref="HouseRules"/>.
/// </summary>
public static class MaterialsHouseRuleChecker
{
    private static readonly Regex Tbd = new(@"\bTBD\b", RegexOptions.IgnoreCase);
    private static readonly Regex Oak = new(@"\bOAK\b", RegexOptions.IgnoreCase);
    private static readonly Regex OakSpecies = new(@"\b(WHITE|RED) OAK\b", RegexOptions.IgnoreCase);
    private static readonly Regex Paint = new(@"\bPAINT", RegexOptions.IgnoreCase);
    private static readonly Regex PaintTag = new(@"^PT-?\d", RegexOptions.IgnoreCase);
    private static readonly Regex StainWord = new(@"\b(STAIN|STAINED|FINISH|WASH)\b", RegexOptions.IgnoreCase);
    private static readonly Regex WoodWord = new(@"\b(OAK|PINE|WALNUT|MAPLE|CHERRY|ASH|WOOD|VENEER)\b", RegexOptions.IgnoreCase);
    private static readonly Regex Tmas = new(@"\bTMAS\b", RegexOptions.IgnoreCase);

    public static IReadOnlyList<HouseRuleWarning> Check(MaterialsList list, HouseRules rules)
    {
        var w = new List<HouseRuleWarning>();
        var pbo = "(PAINT BY OTHERS)";
        void CheckRow(string sheet, string tag, string desc, string? um)
        {
            if (string.IsNullOrWhiteSpace(tag)) w.Add(new(sheet, tag, "empty TAG"));
            if (string.IsNullOrWhiteSpace(desc)) w.Add(new(sheet, tag, "empty DESC"));
            if (Tbd.IsMatch(desc) || (um != null && Tbd.IsMatch(um)))
                w.Add(new(sheet, tag, $"contains TBD - use {rules.UnknownValue}"));
            if (um != null && string.IsNullOrWhiteSpace(um))
                w.Add(new(sheet, tag, $"empty U/M - use {rules.UnknownValue}"));
            if (rules.RequireOakSpecies && Oak.IsMatch(desc) && !OakSpecies.IsMatch(desc))
                w.Add(new(sheet, tag, "oak species not stated (WHITE or RED)"));
            if (rules.PaintByOthers && (Paint.IsMatch(desc) || PaintTag.IsMatch(tag)) && !desc.Contains(pbo, StringComparison.OrdinalIgnoreCase))
                w.Add(new(sheet, tag, "paint without (PAINT BY OTHERS)"));
            if (rules.StainTmas && StainWord.IsMatch(desc) && WoodWord.IsMatch(desc) && !Tmas.IsMatch(desc))
                w.Add(new(sheet, tag, "wood stain/finish without TMAS"));
        }
        foreach (var m in list.Materials) CheckRow("Materials", m.Tag, m.Desc, null);
        foreach (var h in list.Hardware) CheckRow("Hardware", h.Tag, h.Desc, h.Um);

        foreach (var dup in list.Materials.GroupBy(m => m.Tag.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            w.Add(new("Materials", dup.Key, "duplicate TAG"));
        foreach (var dup in list.Hardware.GroupBy(m => m.Tag.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            w.Add(new("Hardware", dup.Key, "duplicate TAG"));
        return w;
    }
}

/// <summary>
/// Fills a copy of "Materials Template.xlsx" (two tabs) the way write-materials.ps1 does, without Excel:
///   Materials: A TAG | B DESC.             (from row 2)
///   Hardware:  A TAG | B QTY (user's; kept) | C U/M | D DESC. | E MAT'L # (user's; kept)
/// DESC columns wrap; every used row (header included) is <see cref="HouseRules.RowHeight"/> (20),
/// or <see cref="HouseRules.WrappedRowHeight"/> (30) when the text wraps.
/// Writes to a NEW temp path only; the caller commits it into the project with ISafeFileWriter.
/// </summary>
public sealed class MaterialsWorkbookWriter
{
    public const string MaterialsSheet = "Materials";
    public const string HardwareSheet = "Hardware";

    public MaterialsWriteResult Write(Stream template, MaterialsList list, HouseRules rules, string destTemp)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(list);
        rules ??= new HouseRules();
        var warnings = MaterialsHouseRuleChecker.Check(list, rules).ToList();

        // CreateNew: never overwrite anything, even in the temp folder.
        using (var fs = new FileStream(destTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            template.CopyTo(fs);

        using (var wb = new XLWorkbook(destTemp))
        {
            var ws = wb.Worksheet(MaterialsSheet);
            int r = 2;
            foreach (var m in list.Materials)
            {
                ws.Cell(r, 1).SetValue(m.Tag.Trim());
                ws.Cell(r, 2).SetValue(m.Desc.Trim());
                r++;
            }
            SetRowHeights(ws, descCol: 2, rules);

            var hw = wb.Worksheet(HardwareSheet);
            r = 2;
            foreach (var h in list.Hardware)
            {
                hw.Cell(r, 1).SetValue(h.Tag.Trim());
                // column B (quantity): only the user's own value, carried over from an existing list
                if (!string.IsNullOrWhiteSpace(h.Qty)) hw.Cell(r, 2).SetValue(h.Qty.Trim());
                hw.Cell(r, 3).SetValue(string.IsNullOrWhiteSpace(h.Um) ? rules.UnknownValue : h.Um.Trim());
                hw.Cell(r, 4).SetValue(h.Desc.Trim());
                // column E (MAT'L #): the user's own column, never filled by the pipeline; kept on a rewrite
                if (!string.IsNullOrWhiteSpace(h.MatlNo)) hw.Cell(r, 5).SetValue(h.MatlNo.Trim());
                r++;
            }
            SetRowHeights(hw, descCol: 4, rules);
            wb.Save();
        }
        return new MaterialsWriteResult(destTemp, warnings, list.Materials.Count, list.Hardware.Count);
    }

    private static void SetRowHeights(IXLWorksheet ws, int descCol, HouseRules rules)
    {
        int last = Math.Max(1, Math.Max(ws.LastRowUsed()?.RowNumber() ?? 1, 1));
        var col = ws.Column(descCol);
        double width = col.Width > 0 ? col.Width : 100;
        for (int i = 1; i <= last; i++)
        {
            var cell = ws.Cell(i, descCol);
            cell.Style.Alignment.WrapText = true;
            ws.Row(i).Height = Wraps(cell.GetString(), width) ? rules.WrappedRowHeight : rules.RowHeight;
        }
    }

    /// <summary>
    /// Whether text wraps in a column of the given Excel width (in "0" character widths).
    /// ClosedXML can't measure fonts, so this estimates: capitals and wide glyphs count more,
    /// spaces and punctuation less. Calibrated for the template's Aptos Narrow 11.
    /// </summary>
    public static bool Wraps(string text, double columnWidthChars)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (text.Contains('\n')) return true;
        double units = 0;
        foreach (var ch in text)
        {
            units += ch switch
            {
                'M' or 'W' or 'm' or 'w' or '@' or '%' => 1.35,
                >= 'A' and <= 'Z' => 1.05,
                'i' or 'l' or 'j' or 't' or 'f' or 'r' or 'I' => 0.5,
                ' ' or '.' or ',' or ':' or ';' or '\'' or '"' or '|' or '!' => 0.45,
                '-' or '(' or ')' or '/' or '[' or ']' => 0.6,
                _ => 0.95,
            };
        }
        return units > columnWidthChars * 0.98;
    }
}
