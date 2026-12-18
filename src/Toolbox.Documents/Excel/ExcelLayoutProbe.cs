using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace Toolbox.Documents.Excel;

/// <summary>What a column holds over a row range, counted from cell types and number formats only.</summary>
/// <param name="Text">Cells holding text (shared, inline or formula strings).</param>
/// <param name="Numeric">Cells holding numbers (values or formulas with a number result).</param>
/// <param name="NumericCurrency">Numeric cells whose number format is currency or accounting.</param>
/// <param name="TextCurrency">Text cells that carry a currency/accounting format (a leftover style, not a price).</param>
/// <param name="CurrencyRows">Rows of the numeric currency cells, so a reader can blank them.</param>
public sealed record ColumnFormatStats(string Column, int Text, int Numeric, int NumericCurrency, int TextCurrency, IReadOnlyList<int> CurrencyRows)
{
    public int NonEmpty => Text + Numeric;
}

/// <summary>
/// Layout questions about a sheet that can be answered without reading prices. Used to map the
/// narrative's columns by their titles before any data cell is read.
/// </summary>
public interface IExcelLayoutProbe
{
    /// <summary>
    /// Text cells (typed text, shared or inline strings) of the rows <paramref name="includeRow"/> accepts, in all
    /// columns. Numbers, formulas and booleans are skipped without decoding (a price is a number; titles are text).
    /// Rows are produced in order; the scan stops after the first row <paramref name="stopAfter"/> accepts, so rows
    /// below it are never decoded. Each row dictionary carries the 1-based row number under "#".
    /// </summary>
    IReadOnlyList<IReadOnlyDictionary<string, string>> ReadTextRows(string path, string sheet, Func<int, bool> includeRow,
        Func<IReadOnlyDictionary<string, string>, bool>? stopAfter = null);

    /// <summary>
    /// Per column, how many cells in rows [<paramref name="fromRow"/>, <paramref name="toRow"/>] hold text or numbers and
    /// how many of them are currency/accounting formatted. Only the cell type and style index are looked at; values are
    /// never decoded.
    /// </summary>
    IReadOnlyDictionary<string, ColumnFormatStats> ColumnFormats(string path, string sheet, int fromRow, int toRow = int.MaxValue);
}

public sealed partial class ExcelService
{
    public IReadOnlyList<IReadOnlyDictionary<string, string>> ReadTextRows(string path, string sheet, Func<int, bool> includeRow,
        Func<IReadOnlyDictionary<string, string>, bool>? stopAfter = null)
    {
        ArgumentNullException.ThrowIfNull(includeRow);
        using var stream = OpenRead(path);
        using var doc = SpreadsheetDocument.Open(stream, false);
        var (wbPart, wsPart) = Parts(doc, sheet);
        var currency = CurrencyStyles(wbPart);

        var result = new List<IReadOnlyDictionary<string, string>>();
        int row = 0;
        var pending = new List<(string Col, bool Shared, string Raw)>();
        bool stop = false;

        bool FlushRow()
        {
            if (row == 0 || !includeRow(row)) { pending.Clear(); return false; }
            var shared = ReadSharedStrings(wbPart, pending.Where(p => p.Shared && int.TryParse(p.Raw, out _)).Select(p => int.Parse(p.Raw)).ToHashSet());
            var d = new Dictionary<string, string>(StringComparer.Ordinal) { [RowKey] = row.ToString() };
            foreach (var (col, isShared, raw) in pending)
            {
                var text = isShared ? (int.TryParse(raw, out var i) && shared.TryGetValue(i, out var s) ? s : "") : raw;
                if (text.Trim().Length > 0) d[col] = text;
            }
            pending.Clear();
            result.Add(d);
            return stopAfter != null && stopAfter(d);
        }

        using (var reader = OpenXmlReader.Create(wsPart))
        {
            reader.Read();
            while (!reader.EOF && !stop)
            {
                if (reader.ElementType == typeof(Row) && reader.IsStartElement)
                {
                    stop = FlushRow();
                    var r = reader.Attributes.FirstOrDefault(a => a.LocalName == "r").Value;
                    row = int.TryParse(r, out var rn) ? rn : row + 1;
                    reader.Read();
                    continue;
                }
                if (reader.ElementType != typeof(Cell) || !reader.IsStartElement) { reader.Read(); continue; }
                string? cellRef = null, type = null, style = null;
                foreach (var a in reader.Attributes)
                {
                    if (a.LocalName == "r") cellRef = a.Value;
                    else if (a.LocalName == "t") type = a.Value;
                    else if (a.LocalName == "s") style = a.Value;
                }
                var (col, cellRow) = SplitRef(cellRef, row);
                bool text = type is "s" or "inlineStr";
                if (col.Length == 0 || cellRow != row || !includeRow(row) || !text) { reader.Skip(); continue; }
                var cell = (Cell)reader.LoadCurrentElement()!;
                pending.Add(type == "s"
                    ? (col, true, cell.CellValue?.Text ?? "")
                    : (col, false, cell.InlineString?.InnerText ?? ""));
            }
            if (!stop) FlushRow();
        }
        return result;
    }

    public IReadOnlyDictionary<string, ColumnFormatStats> ColumnFormats(string path, string sheet, int fromRow, int toRow = int.MaxValue)
    {
        using var stream = OpenRead(path);
        using var doc = SpreadsheetDocument.Open(stream, false);
        var (wbPart, wsPart) = Parts(doc, sheet);
        var currency = CurrencyStyles(wbPart);
        var counts = new Dictionary<string, int[]>(StringComparer.Ordinal); // text, numeric, numericCurrency, textCurrency
        var moneyRows = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        using (var reader = OpenXmlReader.Create(wsPart))
        {
            int row = 0;
            reader.Read();
            while (!reader.EOF)
            {
                if (reader.ElementType == typeof(Row) && reader.IsStartElement)
                {
                    var r = reader.Attributes.FirstOrDefault(a => a.LocalName == "r").Value;
                    row = int.TryParse(r, out var rn) ? rn : row + 1;
                    reader.Read();
                    continue;
                }
                if (reader.ElementType != typeof(Cell) || !reader.IsStartElement) { reader.Read(); continue; }
                string? cellRef = null, type = null, style = null;
                foreach (var a in reader.Attributes)
                {
                    if (a.LocalName == "r") cellRef = a.Value;
                    else if (a.LocalName == "t") type = a.Value;
                    else if (a.LocalName == "s") style = a.Value;
                }
                var (col, cellRow) = SplitRef(cellRef, row);
                if (col.Length == 0 || cellRow < fromRow || cellRow > toRow) { reader.Skip(); continue; }
                // Only whether a value or formula is present is checked; the value itself is not decoded.
                var cell = (Cell)reader.LoadCurrentElement()!;
                bool hasValue = cell.CellValue != null || cell.CellFormula != null || cell.InlineString != null;
                if (!hasValue) continue;
                bool isText = type is "s" or "inlineStr" or "str";
                bool isNumber = type is null or "n" or "e";
                bool money = uint.TryParse(style, out var si) && currency.Contains(si);
                if (!counts.TryGetValue(col, out var c)) counts[col] = c = new int[4];
                if (isText) { c[0]++; if (money) c[3]++; }
                else if (isNumber && money) { c[1]++; c[2]++; (moneyRows.TryGetValue(col, out var l) ? l : moneyRows[col] = []).Add(cellRow); }
                else if (isNumber) c[1]++;
            }
        }
        return counts.ToDictionary(kv => kv.Key, kv => new ColumnFormatStats(kv.Key, kv.Value[0], kv.Value[1], kv.Value[2], kv.Value[3], moneyRows.TryGetValue(kv.Key, out var mr) ? mr : []), StringComparer.Ordinal);
    }

    private static (WorkbookPart, WorksheetPart) Parts(SpreadsheetDocument doc, string sheet)
    {
        var wbPart = doc.WorkbookPart ?? throw new InvalidDataException("Workbook has no workbook part.");
        var sheetEl = wbPart.Workbook.Sheets?.Elements<Sheet>()
            .FirstOrDefault(s => string.Equals(s.Name?.Value, sheet, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Sheet '{sheet}' not found.");
        return (wbPart, (WorksheetPart)wbPart.GetPartById(sheetEl.Id!.Value!));
    }

    /// <summary>Indices of cell styles (the "s" attribute) whose number format is currency or accounting.</summary>
    private static HashSet<uint> CurrencyStyles(WorkbookPart wbPart)
    {
        var set = new HashSet<uint>();
        var ss = wbPart.WorkbookStylesPart?.Stylesheet;
        if (ss?.CellFormats == null) return set;
        var codes = ss.NumberingFormats?.Elements<NumberingFormat>()
            .Where(n => n.NumberFormatId?.Value != null)
            .ToDictionary(n => n.NumberFormatId!.Value, n => n.FormatCode?.Value ?? "") ?? [];
        uint i = 0;
        foreach (var cf in ss.CellFormats.Elements<CellFormat>())
        {
            var id = cf.NumberFormatId?.Value ?? 0;
            if (IsCurrencyFormat(id, codes.GetValueOrDefault(id))) set.Add(i);
            i++;
        }
        return set;
    }

    /// <summary>
    /// True for currency and accounting number formats: built-in ids 5-8 and 41-44, or a custom code with a currency
    /// symbol (a "[$-409]" locale tag alone is not one) or the accounting "_(... * ..." pattern.
    /// </summary>
    public static bool IsCurrencyFormat(uint numFmtId, string? code)
    {
        if (numFmtId is >= 5 and <= 8 or >= 41 and <= 44) return true;
        if (string.IsNullOrEmpty(code)) return false;
        var c = LocaleTagRx().Replace(code, "");
        if (c.IndexOfAny(['$', '€', '£', '¥']) >= 0) return true;
        return c.Contains("_(") && c.Contains('*');
    }

    [GeneratedRegex(@"\[\$-[0-9A-Fa-f]+\]")]
    private static partial Regex LocaleTagRx();
}
