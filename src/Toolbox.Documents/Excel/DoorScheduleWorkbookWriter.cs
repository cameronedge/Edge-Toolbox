using System.Globalization;
using System.Text.RegularExpressions;
using ClosedXML.Excel;

namespace Toolbox.Documents.Excel;

public sealed record DoorScheduleWriteResult(string Path, IReadOnlyList<string> Warnings, int Doors, int Slabs, int Types);

/// <summary>One formula problem found when the written workbook is re-opened.</summary>
public sealed record FormulaProblem(string Sheet, string Cell, string Formula, string Problem);

/// <summary>
/// Fills a copy of the Edge "Door Schedule Template.xlsx" the way door-schedule\scripts\write-door-schedule.ps1 does,
/// with ClosedXML instead of Excel COM:
/// <list type="bullet">
/// <item>Opening Schedule Complete: one row per door from row 26 (max 140); Production Area (E) = Level &amp; Area;
/// jamb depth VIF; notes in W; the top table (rows 8-21) summarises door types with SUMIFS slab counts.</item>
/// <item>Hardware Schedule: one block per set plus the extra blocks (blocks and item rows added or removed as needed),
/// each set's opening count a COUNTIF, and a totals roll-up (qty x set count; same desc + catalog + finish merged).</item>
/// <item>Rough Openings: given, or derived (wood W + 2", H + 1-1/2").</item>
/// <item>Counts: openings and slabs per door type (COUNTIFS / SUMIFS), wood-frame count for jamb LF.</item>
/// </list>
/// Page setup is never touched; the Hardware Schedule print area is set through its Print_Area defined name.
/// Formulas, named ranges and the other template sheets are kept. Writes a NEW temp file only.
/// </summary>
public sealed class DoorScheduleWorkbookWriter
{
    public const string OpeningSheet = "Opening Schedule Complete";
    public const string HardwareSheet = "Hardware Schedule";
    public const string RoughSheet = "Rough Openings";
    public const string CountsSheet = "Counts";
    public const string UnitMatrixSheet = "Unit Matrix";
    public const int FirstDoorRow = 26, LastDoorRow = 165, MaxDoors = LastDoorRow - FirstDoorRow + 1;
    public const int MaxTypes = 14, MaxCountTypes = 13, MaxRoughOpenings = 12;
    public const int MaxLocation = 16, MaxItemDesc = 28, MaxNote = 50;

    private const string SN = "'" + OpeningSheet + "'";
    private const int LastCopyCol = 14; // N: the widest merge on the Hardware Schedule rows

    public static string CountIf(string set) => $"COUNTIF({SN}!$S${FirstDoorRow}:$S${LastDoorRow},\"{set.Replace("\"", "\"\"")}\")";

    public DoorScheduleWriteResult Write(Stream template, DoorScheduleData data, string destTemp)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(data);
        if (data.Doors.Count > MaxDoors) throw new InvalidOperationException($"More than {MaxDoors} doors; the template holds rows {FirstDoorRow}-{LastDoorRow} only.");
        var warnings = new List<string>();

        using (var fs = new FileStream(destTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            template.CopyTo(fs);

        var types = DoorScheduleMath.Types(data.Doors);
        using (var wb = new XLWorkbook(destTemp))
        {
            WriteOpenings(wb.Worksheet(OpeningSheet), data, types, warnings);
            WriteHardware(wb.Worksheet(HardwareSheet), data, warnings);
            WriteRoughOpenings(wb.Worksheet(RoughSheet), data, warnings);
            WriteCounts(wb.Worksheet(CountsSheet), data, types);
            if (wb.TryGetWorksheet(UnitMatrixSheet, out var um))
            {
                Put(um.Cell("R4"), data.Project);
                PutDate(um.Cell("R5"), data.Date);
            }

            foreach (var d in data.Doors.Where(d => d.Location.Length > MaxLocation))
                warnings.Add($"{d.Door}: location \"{d.Location}\" may clip (keep it to {MaxLocation} characters or less).");
            var setNames = new HashSet<string>(data.Sets.Where(s => s.Set is not null).Select(s => s.Set!), StringComparer.Ordinal);
            var orphans = data.Doors.Where(d => !setNames.Contains(d.Hw)).Select(d => d.Door).ToList();
            if (orphans.Count > 0) warnings.Add($"Doors with a hardware set that has no block: {string.Join(", ", orphans)}.");

            foreach (var ws in wb.Worksheets) ws.TabActive = false;
            var os = wb.Worksheet(OpeningSheet);
            os.SetTabActive();
            os.TabSelected = true;
            wb.FullCalculationOnLoad = true; // Excel recalculates every formula when the file is opened
            wb.Save();
        }
        return new DoorScheduleWriteResult(destTemp, warnings, data.Doors.Count, data.Doors.Sum(d => d.Slabs), types.Count);
    }

    // ------------------------------------------------------------------ Opening Schedule

    private static void WriteOpenings(IXLWorksheet sh, DoorScheduleData data, IReadOnlyList<DoorOpening> types, List<string> warnings)
    {
        Put(sh.Cell("U4"), data.Project);
        PutDate(sh.Cell("U5"), data.Date);
        sh.Cell("W25").Value = "Notes";
        sh.Cell("W25").Style.Font.Bold = true;

        int r = FirstDoorRow;
        foreach (var d in data.Doors)
        {
            Put(sh.Cell(r, 1), d.Unit, text: true);
            Put(sh.Cell(r, 2), d.UnitType);
            Put(sh.Cell(r, 3), d.Level);
            Put(sh.Cell(r, 4), d.Area);
            sh.Cell(r, 5).FormulaA1 = $"C{r}&D{r}";
            Put(sh.Cell(r, 6), d.Door, text: true);
            Put(sh.Cell(r, 7), d.Location);
            Put(sh.Cell(r, 8), d.Width, text: true);
            Put(sh.Cell(r, 9), d.Height, text: true);
            Put(sh.Cell(r, 10), d.Handing);
            Put(sh.Cell(r, 11), d.Description);
            sh.Cell(r, 12).Value = d.Slabs;
            Put(sh.Cell(r, 13), d.Thickness, text: true);
            Put(sh.Cell(r, 14), d.Rating);
            Put(sh.Cell(r, 19), d.Hw, text: true);
            Put(sh.Cell(r, 21), "VIF");
            Put(sh.Cell(r, 22), d.Frame);
            Put(sh.Cell(r, 23), d.Notes);
            sh.Range(r, 1, r, 22).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            r++;
        }
        for (int rr = r; rr <= LastDoorRow; rr++) sh.Cell(rr, 5).FormulaA1 = $"C{rr}&D{rr}";
        var notes = sh.Range(FirstDoorRow, 23, LastDoorRow, 23);
        notes.Style.Alignment.WrapText = false;
        notes.Style.Font.FontSize = 9;
        sh.Column(23).Width = 58;

        // door types (top table rows 8-21; O/P "Manual Input" stay)
        if (types.Count > MaxTypes) warnings.Add($"{types.Count} door types; the Opening Schedule top table holds {MaxTypes}.");
        for (int i = 8; i <= 21; i++)
            for (int c = 6; c <= 19; c++)
                if (c != 15 && c != 16) ClearContents(sh.Cell(i, c));
        int t = 0;
        foreach (var ty in types)
        {
            if (t >= MaxTypes) break;
            int rr = 8 + t;
            t++;
            var locs = data.Doors.Where(d => DoorScheduleMath.SameType(d, ty)).Select(d => d.Location)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.InvariantCultureIgnoreCase);
            Put(sh.Cell(rr, 6), $"Type {t}");
            Put(sh.Cell(rr, 7), string.Join(" / ", locs));
            Put(sh.Cell(rr, 8), ty.Width, text: true);
            Put(sh.Cell(rr, 9), ty.Height, text: true);
            Put(sh.Cell(rr, 10), "Varies");
            Put(sh.Cell(rr, 11), ty.Description);
            sh.Cell(rr, 12).FormulaA1 =
                $"SUMIFS($L${FirstDoorRow}:$L${LastDoorRow},$H${FirstDoorRow}:$H${LastDoorRow},H{rr},$I${FirstDoorRow}:$I${LastDoorRow},I{rr},$S${FirstDoorRow}:$S${LastDoorRow},S{rr},$N${FirstDoorRow}:$N${LastDoorRow},N{rr})";
            Put(sh.Cell(rr, 13), ty.Thickness, text: true);
            Put(sh.Cell(rr, 14), ty.Rating);
            Put(sh.Cell(rr, 19), ty.Hw, text: true);
            sh.Range(rr, 6, rr, 22).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }
        var k22 = sh.Cell("K22");
        k22.Value = "TOTAL SLABS";
        k22.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
        k22.Style.Font.Bold = true;
        var l22 = sh.Cell("L22");
        l22.FormulaA1 = "SUM(L8:L21)";
        l22.Style.Font.Bold = true;
        l22.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        sh.Cell("M22").Value = "Openings:";
        sh.Cell("N22").FormulaA1 = $"COUNTA(F{FirstDoorRow}:F{LastDoorRow})";
        sh.Cell("N22").Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
    }

    // ------------------------------------------------------------------ Hardware Schedule

    /// <summary>Row of the "QTY (EA)" header of the totals table.</summary>
    internal static int SumHeader(IXLWorksheet hs)
    {
        for (int i = 1; i <= 400; i++)
            if (hs.Cell(i, 2).GetString() == "QTY (EA)") return i;
        throw new InvalidDataException("Hardware Schedule: the 'QTY (EA)' totals header was not found.");
    }

    /// <summary>Title rows of the set blocks: column B filled and "QTY" two rows below.</summary>
    internal static List<int> Titles(IXLWorksheet hs)
    {
        int s = SumHeader(hs);
        var o = new List<int>();
        for (int i = 1; i < s; i++)
            if (hs.Cell(i, 2).GetString().Length > 0 && hs.Cell(i + 2, 2).GetString() == "QTY") o.Add(i);
        return o;
    }

    private static void WriteHardware(IXLWorksheet hs, DoorScheduleData data, List<string> warnings)
    {
        PutDate(Right(hs.Cell("E4")), data.Date, leftAlign: true);
        Put(Right(hs.Cell("E3")), data.Project);

        var blocks = data.Sets.Concat(data.ExtraBlocks.Select(b => b with { Set = null })).ToList();
        if (blocks.Count == 0) throw new InvalidOperationException("No hardware sets to write.");

        // add or remove whole blocks (copies of the last block, placed before the totals)
        var tt = Titles(hs);
        if (tt.Count == 0) throw new InvalidDataException("Hardware Schedule: no set blocks found in the template.");
        while (tt.Count < blocks.Count)
        {
            int a = tt[^1], b = SumHeader(hs) - 2, n = b - a + 1;
            hs.Row(b + 1).InsertRowsAbove(n);
            hs.Range(a, 1, b, LastCopyCol).CopyTo(hs.Cell(b + 1, 1));
            for (int i = 0; i < n; i++) hs.Row(b + 1 + i).Height = hs.Row(a + i).Height;
            tt = Titles(hs);
        }
        while (tt.Count > blocks.Count)
        {
            int a = tt[^1], b = SumHeader(hs) - 2;
            hs.Rows(a, b).Delete(); // safe-write-ok: deletes worksheet ROWS inside the temp workbook, not a file
            tt = Titles(hs);
        }

        // size item rows, last block first so earlier positions stay valid
        for (int k = blocks.Count - 1; k >= 0; k--)
        {
            tt = Titles(hs);
            int first = tt[k] + 3, end = BlockEnd(hs, tt, k);
            int cap = end - first + 1, need = Math.Max(1, blocks[k].Items.Count);
            if (need > cap) hs.Row(first + 1).InsertRowsAbove(need - cap);
        }

        tt = Titles(hs);
        var g0 = hs.Cell(tt[0] + 3, 7);
        int notesCols = g0.MergedRange()?.ColumnCount() ?? 1;
        var refCell = hs.Cell(tt[0] + 3, 2);
        string fontName = refCell.Style.Font.FontName;
        double fontSize = refCell.Style.Font.FontSize;

        for (int k = 0; k < blocks.Count; k++)
        {
            var bk = blocks[k];
            int tr = tt[k], first = tr + 3, end = BlockEnd(hs, tt, k);
            Put(MergeFirst(hs.Cell(tr, 2)), bk.Title);
            var sub = MergeFirst(hs.Cell(tr + 1, 2));
            Put(sub, bk.Subtitle);
            var cc = Right(hs.Cell(tr + 1, 2));
            if (bk.Set is not null)
            {
                cc.FormulaA1 = $"{CountIf(bk.Set)}&\" OPENINGS (per Opening Schedule)\"";
                cc.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                cc.Style.Font.Bold = true;
            }
            else ClearContents(cc);

            for (int rr = first; rr <= end; rr++)
            {
                int i = rr - first;
                for (int c = 2; c <= 6; c++) ClearContents(hs.Cell(rr, c));
                var ng = hs.Range(rr, 7, rr, 6 + notesCols);
                ng.Unmerge();
                ng.Clear(XLClearOptions.Contents);
                if (notesCols > 1) ng.Merge();
                ng.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                ng.Style.Alignment.WrapText = false;
                var row = hs.Range(rr, 2, rr, 6 + notesCols);
                row.Style.Fill.BackgroundColor = XLColor.NoColor;
                row.Style.Font.FontName = fontName;
                row.Style.Font.FontSize = fontSize;
                row.Style.Font.Bold = false;
                row.Style.Font.FontColor = XLColor.Black;
                row.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                row.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
                hs.Row(rr).Height = hs.Row(first).Height;
                if (i >= bk.Items.Count) continue;
                var it = bk.Items[i];
                PutQty(hs.Cell(rr, 2), it.Qty);
                Put(hs.Cell(rr, 3), it.Desc);
                Put(hs.Cell(rr, 4), it.Catalog);
                Put(hs.Cell(rr, 5), it.Finish);
                Put(hs.Cell(rr, 6), it.Mfr);
                Put(hs.Cell(rr, 7), it.Note);
                if (it.Desc.Length > MaxItemDesc) warnings.Add($"Long item description may clip: '{it.Desc}'.");
                if (it.Note.Length > MaxNote) warnings.Add($"Long note may clip: '{it.Note}'.");
            }
        }

        // totals roll-up (numbered sets only)
        var agg = new List<(string Desc, string Catalog, string Finish, List<string> Terms)>();
        foreach (var s in data.Sets.Where(s => s.Set is not null))
            foreach (var it in s.Items)
            {
                var e = agg.FindIndex(a => a.Desc == it.Desc && a.Catalog == it.Catalog && a.Finish == it.Finish);
                if (e < 0) { agg.Add((it.Desc, it.Catalog, it.Finish, [])); e = agg.Count - 1; }
                if (TryNumber(it.Qty, out var q)) agg[e].Terms.Add($"{q.ToString(CultureInfo.InvariantCulture)}*{CountIf(s.Set!)}");
                else warnings.Add($"Set {s.Set}: '{it.Desc}' qty \"{it.Qty}\" is not a number; it is left out of the totals.");
            }
        int sh0 = SumHeader(hs);
        var tot = hs.Cell(sh0 - 1, 2);
        tot.Value = "HARDWARE TOTALS (calculated from Opening Schedule)";
        tot.Style.Font.Bold = true;
        int capRows = 0;
        for (int i = sh0 + 1; i <= sh0 + 40; i++)
        {
            if (hs.Cell(i, 9).GetString().StartsWith("PO SUBMITTED", StringComparison.Ordinal)) break;
            capRows++;
        }
        if (agg.Count > capRows) hs.Row(sh0 + 2).InsertRowsAbove(agg.Count - capRows);
        var sref = hs.Cell(sh0 + 1, 2);
        string tFont = sref.Style.Font.FontName;
        double tSize = sref.Style.Font.FontSize;
        int r = sh0 + 1;
        foreach (var a in agg)
        {
            if (a.Terms.Count > 0) hs.Cell(r, 2).FormulaA1 = string.Join("+", a.Terms);
            else hs.Cell(r, 2).Value = "TBD";
            Put(hs.Cell(r, 3), a.Desc);
            Put(hs.Cell(r, 4), a.Catalog);
            Put(hs.Cell(r, 5), a.Finish);
            var g = hs.Range(r, 2, r, 5);
            g.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            g.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
            g.Style.Fill.BackgroundColor = XLColor.NoColor;
            g.Style.Font.FontName = tFont;
            g.Style.Font.FontSize = tSize;
            hs.Cell(r, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            r++;
        }
        int legend = r;
        for (int i = r; i <= r + 40; i++)
            if (hs.Cell(i, 9).GetString().StartsWith("PO ORDERED", StringComparison.Ordinal)) { legend = i; break; }
        // Print area through the sheet's Print_Area defined name (ClosedXML stores PrintAreas as _xlnm.Print_Area);
        // no page setup property is changed.
        hs.PageSetup.PrintAreas.Clear();
        hs.PageSetup.PrintAreas.Add($"B1:I{legend}");
    }

    private static int BlockEnd(IXLWorksheet hs, IReadOnlyList<int> tt, int k) => k < tt.Count - 1 ? tt[k + 1] - 2 : SumHeader(hs) - 3;

    // ------------------------------------------------------------------ Rough Openings / Counts

    private static void WriteRoughOpenings(IXLWorksheet ro, DoorScheduleData data, List<string> warnings)
    {
        Put(Right(ro.Cell("F3")), data.Project);
        PutDate(Right(ro.Cell("F4")), data.Date);
        var ros = data.RoughOpenings is { Count: > 0 } given ? given : DoorScheduleMath.DeriveRoughOpenings(data.Doors);
        if (ros.Count > MaxRoughOpenings) warnings.Add($"{ros.Count} rough opening rows; the sheet holds {MaxRoughOpenings} (rows 14-25).");
        for (int i = 0; i < Math.Min(MaxRoughOpenings, ros.Count); i++)
        {
            var q = ros[i];
            int rr = 14 + i;
            Put(ro.Cell(rr, 2), q.Desc, text: true);
            Put(ro.Cell(rr, 3), q.Width, text: true);
            Put(ro.Cell(rr, 4), q.Height, text: true);
            Put(ro.Cell(rr, 5), q.RoWidth, text: true);
            Put(ro.Cell(rr, 6), q.RoHeight, text: true);
            Put(ro.Cell(rr, 7), q.Notes, text: true);
        }
    }

    private static void WriteCounts(IXLWorksheet ct, DoorScheduleData data, IReadOnlyList<DoorOpening> types)
    {
        Put(ct.Cell("I4"), data.Project);
        ct.Cell("K10").Value = "Hdwr Set";
        ct.Range("A11:K24").Clear(XLClearOptions.Contents);
        int t = 0;
        foreach (var ty in types)
        {
            if (t >= MaxCountTypes) break;
            int rr = 11 + t;
            t++;
            Put(ct.Cell(rr, 1), $"Type {t}");
            Put(ct.Cell(rr, 2), ty.Description);
            Put(ct.Cell(rr, 3), ty.Width, text: true);
            Put(ct.Cell(rr, 4), ty.Height, text: true);
            Put(ct.Cell(rr, 5), ty.Thickness, text: true);
            Put(ct.Cell(rr, 7), DoorScheduleMath.FrameKind(ty.Frame));
            Put(ct.Cell(rr, 8), ty.Rating);
            Put(ct.Cell(rr, 11), ty.Hw, text: true);
            var crit = $"{SN}!$H${FirstDoorRow}:$H${LastDoorRow},C{rr},{SN}!$I${FirstDoorRow}:$I${LastDoorRow},D{rr},{SN}!$S${FirstDoorRow}:$S${LastDoorRow},K{rr},{SN}!$N${FirstDoorRow}:$N${LastDoorRow},H{rr}";
            ct.Cell(rr, 9).FormulaA1 = $"COUNTIFS({crit})";
            ct.Cell(rr, 10).FormulaA1 = $"SUMIFS({SN}!$L${FirstDoorRow}:$L${LastDoorRow},{crit})";
        }
        int tr = 11 + t;
        ct.Cell(tr, 8).Value = "TOTAL";
        ct.Cell(tr, 9).FormulaA1 = $"SUM(I11:I{tr - 1})";
        ct.Cell(tr, 10).FormulaA1 = $"SUM(J11:J{tr - 1})";
        ct.Range(tr, 8, tr, 10).Style.Font.Bold = true;
        ct.Cell("E31").FormulaA1 = $"COUNTIFS({SN}!$V${FirstDoorRow}:$V${LastDoorRow},\"WD*\")";
        ct.Cell("F31").Value = "VIF (existing walls)";
        ct.Range("E32:G33").Clear(XLClearOptions.Contents);
    }

    // ------------------------------------------------------------------ verification

    /// <summary>
    /// Re-opens a written workbook and checks every formula on the sheets this writer fills: no #REF! in the formula
    /// text, every referenced sheet exists, and (where ClosedXML can evaluate it) the value is not an error.
    /// </summary>
    public static IReadOnlyList<FormulaProblem> Verify(string path, out int formulasChecked, out int evaluated)
    {
        var problems = new List<FormulaProblem>();
        formulasChecked = 0;
        evaluated = 0;
        using var wb = new XLWorkbook(path);
        var sheetNames = new HashSet<string>(wb.Worksheets.Select(w => w.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { OpeningSheet, HardwareSheet, RoughSheet, CountsSheet, UnitMatrixSheet })
        {
            if (!wb.TryGetWorksheet(name, out var ws)) { problems.Add(new(name, "", "", "sheet missing")); continue; }
            foreach (var c in ws.CellsUsed(XLCellsUsedOptions.All).Where(c => c.HasFormula))
            {
                formulasChecked++;
                var f = c.FormulaA1;
                if (f.Contains("#REF!", StringComparison.OrdinalIgnoreCase)) { problems.Add(new(name, c.Address.ToString()!, f, "#REF! in formula")); continue; }
                foreach (Match m in Regex.Matches(f, @"'([^']+)'!|\b([A-Za-z_][\w.]*)!"))
                {
                    var sheet = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                    if (!sheetNames.Contains(sheet)) problems.Add(new(name, c.Address.ToString()!, f, $"references missing sheet '{sheet}'"));
                }
                try
                {
                    var v = c.Value;
                    evaluated++;
                    if (v.IsError) problems.Add(new(name, c.Address.ToString()!, f, "evaluates to " + v.GetError()));
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // not evaluable by ClosedXML: the reference checks above still ran
                }
            }
        }
        return problems;
    }

    // ------------------------------------------------------------------ helpers

    private static IXLCell MergeFirst(IXLCell cell) => cell.MergedRange()?.FirstCell() ?? cell;

    /// <summary>
    /// The cell the PS script reaches with MergeArea.Cells(1,1).Offset(0, MergeArea.Columns.Count): one column right of a
    /// plain cell; for a merge n wide, the last cell of the same-size block to its right (B8:C8 -> E8).
    /// </summary>
    private static IXLCell Right(IXLCell cell)
    {
        var m = cell.MergedRange();
        if (m is null) return cell.CellRight();
        int n = m.ColumnCount();
        var first = m.FirstCell();
        return cell.Worksheet.Cell(first.Address.RowNumber, first.Address.ColumnNumber + 2 * n - 1);
    }

    private static void ClearContents(IXLCell cell)
    {
        var m = cell.MergedRange();
        if (m is not null) m.Clear(XLClearOptions.Contents);
        else cell.Clear(XLClearOptions.Contents);
    }

    private static void Put(IXLCell cell, string? value, bool text = false)
    {
        if (text) cell.Style.NumberFormat.Format = "@";
        if (string.IsNullOrEmpty(value)) cell.Value = Blank.Value;
        else cell.SetValue(value);
    }

    private static void PutQty(IXLCell cell, string qty)
    {
        if (TryNumber(qty, out var q)) cell.Value = q;
        else Put(cell, qty);
    }

    private static bool TryNumber(string? s, out double value) =>
        double.TryParse((s ?? "").Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out value);

    private static void PutDate(IXLCell cell, string date, bool leftAlign = false)
    {
        if (DateTime.TryParseExact(date.Trim(), ["M/d/yyyy", "MM/dd/yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            cell.Value = d;
            cell.Style.NumberFormat.Format = "m/d/yyyy";
        }
        else Put(cell, date);
        if (leftAlign) cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
    }
}
