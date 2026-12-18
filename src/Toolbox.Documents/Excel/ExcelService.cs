using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace Toolbox.Documents.Excel;

/// <summary>
/// Reads .xlsx files without Excel. <see cref="ReadRows"/> streams the sheet XML (SAX) and
/// only decodes cells whose column is on the allow-list: values in any other column are
/// skipped unread, and shared strings are resolved only for the indices that allow-listed
/// cells point to. This is how pricing columns stay out of memory, logs and prompts.
/// The file is opened read-only with FileShare.ReadWrite so an open Excel session is not disturbed.
/// </summary>
public sealed partial class ExcelService : IExcelService, IExcelLayoutProbe
{
    public IReadOnlyList<string> SheetNames(string path)
    {
        using var stream = OpenRead(path);
        using var doc = SpreadsheetDocument.Open(stream, false);
        var sheets = doc.WorkbookPart?.Workbook.Sheets?.Elements<Sheet>() ?? [];
        return sheets.Select(s => s.Name?.Value ?? "").ToList();
    }

    public IReadOnlyList<IReadOnlyDictionary<string, string>> ReadRows(
        string path, string sheet, IReadOnlyList<string> allowedColumns, int firstRow = 1)
    {
        ArgumentNullException.ThrowIfNull(allowedColumns);
        if (allowedColumns.Count == 0) throw new ArgumentException("At least one allowed column is required.", nameof(allowedColumns));
        var allowed = new HashSet<string>(allowedColumns.Select(NormalizeColumn), StringComparer.Ordinal);

        using var stream = OpenRead(path);
        using var doc = SpreadsheetDocument.Open(stream, false);
        var wbPart = doc.WorkbookPart ?? throw new InvalidDataException("Workbook has no workbook part.");
        var sheetEl = wbPart.Workbook.Sheets?.Elements<Sheet>()
            .FirstOrDefault(s => string.Equals(s.Name?.Value, sheet, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Sheet '{sheet}' not found.");
        var wsPart = (WorksheetPart)wbPart.GetPartById(sheetEl.Id!.Value!);

        // Pass 1: stream the sheet, keep raw values of allow-listed cells only.
        var raw = new List<(int Row, string Col, CellKind Kind, string Value)>();
        var neededShared = new HashSet<int>();
        using (var reader = OpenXmlReader.Create(wsPart))
        {
            int implicitRow = 0;
            // Skip() and LoadCurrentElement() already advance the reader, so Read() is only
            // called on the branches that did not consume the element.
            reader.Read();
            while (!reader.EOF)
            {
                if (reader.ElementType == typeof(Row) && reader.IsStartElement)
                {
                    var r = reader.Attributes.FirstOrDefault(a => a.LocalName == "r").Value;
                    implicitRow = int.TryParse(r, out var rn) ? rn : implicitRow + 1;
                    reader.Read();
                    continue;
                }
                if (reader.ElementType != typeof(Cell) || !reader.IsStartElement) { reader.Read(); continue; }

                string? cellRef = null, type = null;
                foreach (var a in reader.Attributes)
                {
                    if (a.LocalName == "r") cellRef = a.Value;
                    else if (a.LocalName == "t") type = a.Value;
                }
                var (col, row) = SplitRef(cellRef, implicitRow);
                if (row < firstRow || !allowed.Contains(col))
                {
                    reader.Skip(); // never decode this cell
                    continue;
                }
                var cell = (Cell)reader.LoadCurrentElement()!;
                var kind = type switch
                {
                    "s" => CellKind.Shared,
                    "inlineStr" => CellKind.Inline,
                    "b" => CellKind.Bool,
                    _ => CellKind.Plain,
                };
                string value = kind == CellKind.Inline
                    ? cell.InlineString?.InnerText ?? ""
                    : cell.CellValue?.Text ?? "";
                if (kind == CellKind.Shared && int.TryParse(value, out var idx)) neededShared.Add(idx);
                raw.Add((row, col, kind, value));
            }
        }

        // Pass 2: resolve only the shared strings that allow-listed cells reference.
        var shared = ReadSharedStrings(wbPart, neededShared);

        var rows = new SortedDictionary<int, Dictionary<string, string>>();
        foreach (var (row, col, kind, value) in raw)
        {
            string text = kind switch
            {
                CellKind.Shared => int.TryParse(value, out var i) && shared.TryGetValue(i, out var s) ? s : "",
                CellKind.Bool => value == "1" ? "TRUE" : "FALSE",
                _ => value,
            };
            if (!rows.TryGetValue(row, out var dict)) rows[row] = dict = new Dictionary<string, string>(StringComparer.Ordinal);
            dict[col] = text;
        }

        // Dense output from firstRow to the last row that holds any allow-listed value,
        // with every allowed column present ("" when empty). "#" carries the 1-based row number.
        var result = new List<IReadOnlyDictionary<string, string>>();
        if (rows.Count == 0) return result;
        int last = rows.Keys.Max();
        var cols = allowed.OrderBy(c => c.Length).ThenBy(c => c, StringComparer.Ordinal).ToList();
        for (int r = firstRow; r <= last; r++)
        {
            rows.TryGetValue(r, out var found);
            var d = new Dictionary<string, string>(StringComparer.Ordinal) { [RowKey] = r.ToString() };
            foreach (var c in cols) d[c] = found != null && found.TryGetValue(c, out var v) ? v : "";
            result.Add(d);
        }
        return result;
    }

    /// <summary>Key under which <see cref="ReadRows"/> stores the 1-based worksheet row number.</summary>
    public const string RowKey = "#";

    private enum CellKind { Plain, Shared, Inline, Bool }

    private static Dictionary<int, string> ReadSharedStrings(WorkbookPart wbPart, HashSet<int> needed)
    {
        var map = new Dictionary<int, string>();
        var sst = wbPart.SharedStringTablePart;
        if (sst == null || needed.Count == 0) return map;
        int maxNeeded = needed.Max();
        using var reader = OpenXmlReader.Create(sst);
        int index = -1;
        reader.Read();
        while (!reader.EOF)
        {
            if (reader.ElementType != typeof(SharedStringItem) || !reader.IsStartElement) { reader.Read(); continue; }
            index++;
            if (index > maxNeeded) break;
            if (!needed.Contains(index)) { reader.Skip(); continue; }
            var item = (SharedStringItem)reader.LoadCurrentElement()!;
            // Text of plain <t> plus rich-text runs <r><t>, ignoring phonetic runs.
            map[index] = item.Text?.Text
                ?? string.Concat(item.Elements<Run>().Select(r => r.Text?.Text ?? ""));
        }
        return map;
    }

    private static Stream OpenRead(string path) =>
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    internal static string NormalizeColumn(string col)
    {
        var c = col.Trim().ToUpperInvariant();
        if (c.Length == 0 || c.Length > 3 || !c.All(ch => ch is >= 'A' and <= 'Z'))
            throw new ArgumentException($"Not a column letter: '{col}'.");
        return c;
    }

    private static (string Col, int Row) SplitRef(string? cellRef, int implicitRow)
    {
        if (string.IsNullOrEmpty(cellRef)) return ("", implicitRow); // no ref: cannot prove column, treat as not allowed
        int i = 0;
        while (i < cellRef.Length && char.IsLetter(cellRef[i])) i++;
        var col = cellRef[..i].ToUpperInvariant();
        return (col, int.TryParse(cellRef[i..], out var r) ? r : implicitRow);
    }

    /// <summary>Column letters from first to last inclusive, e.g. Range("A","N").</summary>
    public static IReadOnlyList<string> ColumnRange(string first, string last)
    {
        int a = ToIndex(NormalizeColumn(first)), b = ToIndex(NormalizeColumn(last));
        return Enumerable.Range(a, b - a + 1).Select(ToLetters).ToList();
    }

    private static int ToIndex(string col) => col.Aggregate(0, (n, ch) => n * 26 + (ch - 'A' + 1));

    private static string ToLetters(int index)
    {
        var s = "";
        while (index > 0) { int m = (index - 1) % 26; s = (char)('A' + m) + s; index = (index - 1) / 26; }
        return s;
    }
}
