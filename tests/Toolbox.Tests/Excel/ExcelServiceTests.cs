using ClosedXML.Excel;
using Toolbox.Documents.Excel;

namespace Toolbox.Tests.Excel;

public class ExcelServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "toolbox-w4-tests", Guid.NewGuid().ToString("N"));

    public ExcelServiceTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string MakeWorkbook()
    {
        var path = Path.Combine(_dir, "book.xlsx");
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("Data");
        ws.Cell("A1").Value = "Dwg No";
        ws.Cell("B1").Value = "Desc";
        ws.Cell("C1").Value = "PRICE";
        ws.Cell("A2").Value = "A-01";
        ws.Cell("B2").Value = "Line one\nsecond line";
        ws.Cell("C2").Value = "SECRET-12345.67";   // shared string in a blocked column
        ws.Cell("D2").Value = 9876.5;              // number in a blocked column
        ws.Cell("A4").Value = 42;
        ws.Cell("B4").Value = true;
        ws.Cell("C4").Value = "SECRET-AGAIN";
        ws.Cell("B5").FormulaA1 = "=A4*2";
        wb.AddWorksheet("Other").Cell("A1").Value = "x";
        wb.SaveAs(path);
        return path;
    }

    [Fact]
    public void Returns_only_allowed_columns_with_row_numbers()
    {
        var path = MakeWorkbook();
        var rows = new ExcelService().ReadRows(path, "Data", ["A", "B"]);
        Assert.Equal(5, rows.Count); // rows 1..5, dense
        foreach (var r in rows)
        {
            Assert.Equal(["#", "A", "B"], r.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
            Assert.DoesNotContain(r.Values, v => v.Contains("SECRET") || v.Contains("9876"));
        }
        Assert.Equal("A-01", rows[1]["A"]);
        Assert.Equal("Line one\nsecond line", rows[1]["B"]);
        Assert.Equal("", rows[2]["A"]);
        Assert.Equal("42", rows[3]["A"]);
        Assert.Equal("TRUE", rows[3]["B"]);
        Assert.Equal("4", rows[3]["#"]);
    }

    [Fact]
    public void FirstRow_skips_earlier_rows()
    {
        var rows = new ExcelService().ReadRows(MakeWorkbook(), "Data", ["A"], firstRow: 4);
        Assert.Equal("4", rows[0]["#"]);
        Assert.Equal("42", rows[0]["A"]);
    }

    [Fact]
    public void Sheet_names_and_missing_sheet()
    {
        var path = MakeWorkbook();
        var x = new ExcelService();
        Assert.Equal(["Data", "Other"], x.SheetNames(path));
        Assert.Throws<KeyNotFoundException>(() => x.ReadRows(path, "Nope", ["A"]));
        Assert.Throws<ArgumentException>(() => x.ReadRows(path, "Data", []));
        Assert.Throws<ArgumentException>(() => x.ReadRows(path, "Data", ["A1"]));
    }

    [Fact]
    public void Column_range_helper()
    {
        Assert.Equal(["A", "B", "C"], ExcelService.ColumnRange("A", "C"));
        Assert.Equal(14, ExcelService.ColumnRange("A", "N").Count);
        Assert.Equal(["Y", "Z", "AA", "AB"], ExcelService.ColumnRange("Y", "AB"));
    }

    [Fact]
    public void Reads_a_file_that_is_open_for_writing_elsewhere()
    {
        var path = MakeWorkbook();
        using var hold = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        Assert.NotEmpty(new ExcelService().ReadRows(path, "Data", ["A"]));
    }
}
