using ClosedXML.Excel;

namespace Toolbox.Documents.Excel;

/// <summary>One line of the "Out of scope" sheet.</summary>
public sealed record ScopeNoteRow(string Group, string Kind, string Item, string Sheet, string Reason);

/// <summary>
/// Adds an "Out of scope" sheet to a workbook that was just written (a temp file, before it is committed): what the
/// schedule shows that Edge's scope leaves out, and in-scope items the schedule doesn't show. A scoped run lists them
/// here instead of dropping them silently. Plain values only; the template's sheets are not touched.
/// </summary>
public static class ScopeNoteSheet
{
    public const string DefaultName = "Out of scope";

    public static void Append(string workbookPath, IReadOnlyList<ScopeNoteRow> rows, string sheetName = DefaultName)
    {
        if (rows.Count == 0) return;
        using var wb = new XLWorkbook(workbookPath);
        if (wb.Worksheets.Contains(sheetName)) sheetName += " 2"; // never replaces a sheet the template has
        var ws = wb.Worksheets.Add(sheetName);
        ws.Cell(1, 1).Value = "Scope check";
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(2, 1).Value = "Items the run did not read because they are outside Edge's scope, and in-scope items the schedule doesn't show. Check them before issuing.";
        string[] head = ["Group", "Kind", "Item", "Sheet", "Reason"];
        for (int c = 0; c < head.Length; c++)
        {
            ws.Cell(4, c + 1).Value = head[c];
            ws.Cell(4, c + 1).Style.Font.Bold = true;
            ws.Cell(4, c + 1).Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        }
        int r = 5;
        foreach (var row in rows)
        {
            ws.Cell(r, 1).Value = row.Group;
            ws.Cell(r, 2).Value = row.Kind;
            ws.Cell(r, 3).Value = row.Item;
            ws.Cell(r, 4).Value = row.Sheet;
            ws.Cell(r, 5).Value = row.Reason;
            r++;
        }
        ws.Column(1).Width = 34;
        ws.Column(2).Width = 14;
        ws.Column(3).Width = 14;
        ws.Column(4).Width = 10;
        ws.Column(5).Width = 90;
        wb.Save();
    }

    /// <summary>The rows of the sheet, or none when the workbook has no such sheet (tests, revisions).</summary>
    public static IReadOnlyList<ScopeNoteRow> Read(string workbookPath, string sheetName = DefaultName)
    {
        using var wb = new XLWorkbook(workbookPath);
        if (!wb.Worksheets.TryGetWorksheet(sheetName, out var ws)) return [];
        var list = new List<ScopeNoteRow>();
        for (int r = 5; !ws.Cell(r, 3).IsEmpty(); r++)
            list.Add(new ScopeNoteRow(ws.Cell(r, 1).GetString(), ws.Cell(r, 2).GetString(), ws.Cell(r, 3).GetString(),
                ws.Cell(r, 4).GetString(), ws.Cell(r, 5).GetString()));
        return list;
    }
}
