using ClosedXML.Excel;
using Toolbox.Documents.Excel;
using Toolbox.Tools.Narrative;

namespace Toolbox.Tests.Tools;

public class DrawingRefParserTests
{
    private static string Show(RefParseResult r) => string.Join(" ", r.Refs.Select(x => x.ToString()));

    [Theory]
    [InlineData("1/A726", "1/A726")]
    [InlineData("1A to 1D/A726", "1A/A726 1B/A726 1C/A726 1D/A726")]
    [InlineData("4A TO 4D/A726", "4A/A726 4B/A726 4C/A726 4D/A726")]
    [InlineData("1-2-3-4/A730", "1/A730 2/A730 3/A730 4/A730")]
    [InlineData("13,14/A731", "13/A731 14/A731")]
    [InlineData("A710", "A710")]
    [InlineData("A710 5/A758", "5/A758 A710")]
    [InlineData("1-2-3-4/A730\n1/A757\n4/A760", "1/A730 2/A730 3/A730 4/A730 1/A757 4/A760")]
    [InlineData("1/A720\r\n1/A721", "1/A720 1/A721")]
    [InlineData("1-2-3-5-7/A733\n9-10/A732\n1-4-5/A760", "1/A733 2/A733 3/A733 5/A733 7/A733 9/A732 10/A732 1/A760 4/A760 5/A760")]
    [InlineData("3 to 6/A740", "3/A740 4/A740 5/A740 6/A740")]
    [InlineData("1/a726", "1/A726")]
    [InlineData("2/A-501", "2/A-501")]
    [InlineData("1/A7.26", "1/A7.26")]
    [InlineData("A7.10", "A7.10")]
    [InlineData("A7.10\n2/A8.01", "A7.10 2/A8.01")]
    [InlineData("A7.10, A7.11", "A7.10 A7.11")]
    public void Parses(string cell, string expected)
    {
        var r = DrawingRefParser.Parse(cell);
        Assert.Equal(expected, Show(r));
        Assert.Empty(r.Unparsed);
    }

    [Fact]
    public void Details_line_then_sheet_line_is_joined_and_marked_inferred()
    {
        var r = DrawingRefParser.Parse("2-3-4-5-6-7-8\nA750");
        Assert.Equal("2/A750 3/A750 4/A750 5/A750 6/A750 7/A750 8/A750", Show(r));
        Assert.All(r.Refs, x => Assert.True(x.Inferred));
    }

    [Theory]
    [InlineData("SEE SPEC", "SEE SPEC")]
    [InlineData("1/A726\nby others", "by others")]
    [InlineData("Plan 1A.0", "Plan 1A.0")]
    public void Keeps_unparseable_text(string cell, string unparsed)
    {
        var r = DrawingRefParser.Parse(cell);
        Assert.Contains(unparsed, r.Unparsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n ")]
    public void Empty_cells(string? cell)
    {
        var r = DrawingRefParser.Parse(cell);
        Assert.Empty(r.Refs);
        Assert.Empty(r.Unparsed);
    }

    [Fact]
    public void Duplicate_refs_collapse() =>
        Assert.Equal("1/A726", Show(DrawingRefParser.Parse("1/A726\n1/A726")));
}

public class NarrativeReaderTests
{
    private const string Wacc = @"C:\dev\Toolbox-fixtures\WACC\Drafting\8 Narratives\Waldorf Astoria Narrative.xlsx";

    [Fact]
    public void Reads_wacc_work_orders()
    {
        if (!File.Exists(Wacc)) return; // fixtures not on this machine
        var res = new NarrativeReader(new ExcelService()).Read(Wacc);

        Assert.Equal(22, res.WorkOrders.Count);
        Assert.Equal("A-01", res.WorkOrders[0].DwgNo);
        Assert.Equal("A-22", res.WorkOrders[^1].DwgNo);
        Assert.Equal(27, res.BuilderList.Count); // F-01..F-05 + A-01..A-22

        var a04 = res.WorkOrders.Single(w => w.DwgNo == "A-04");
        Assert.Equal("Concierge - G100", a04.Description);
        Assert.Equal("Lobby - East", a04.Region);
        Assert.Equal(10, a04.Lines.Count);
        Assert.Equal(["A710", "1/A730", "2/A730", "3/A730", "4/A730", "1/A757", "4/A760"], a04.Refs.Select(r => r.ToString()));
        Assert.Equal(["A710", "A730", "A757", "A760"], a04.Sheets);
        var first = a04.Lines[0];
        Assert.StartsWith("WD-1000 Plain Sawn Heart Pine", first.Description);
        Assert.Equal("G100", first.Area);
        Assert.Equal("WD-1000 Wall Paneling", first.ScopeCode);
        Assert.Equal("SF", first.UnitOfMeasure);
        Assert.Equal(770m, first.Quantity);

        // A-05 holds a second section ("Elevator Lobby - G106") under the same Dwg No.
        var a05 = res.WorkOrders.Single(w => w.DwgNo == "A-05");
        Assert.Equal("Front Desk", a05.Description);
        Assert.Contains("Elevator Lobby - G106", a05.Sections);
        Assert.Contains(a05.Refs, r => r.Inferred && r.Sheet == "A750");

        // A-01 uses the "1A to 1D" form.
        var a01 = res.WorkOrders.Single(w => w.DwgNo == "A-01");
        Assert.Equal(["1/A726", "1A/A726", "1B/A726", "1C/A726", "1D/A726"], a01.Refs.Select(r => r.ToString()));

        Assert.Equal(0, res.UnparsedCount);
        Assert.True(res.RefCount > 50);
        // Floor plan WOs exist only in the builder; they are reported, not errors.
        Assert.Contains(res.Warnings, w => w.StartsWith("F-01:"));
    }

    [Fact]
    public void Pricing_column_is_never_requested()
    {
        Assert.DoesNotContain("J", NarrativeReader.NarrativeColumns);
        if (!File.Exists(Wacc)) return;
        var spy = new SpyExcel(new ExcelService());
        new NarrativeReader(spy).Read(Wacc);
        Assert.All(spy.Requested, cols => Assert.DoesNotContain("J", cols));
        Assert.All(spy.Returned, row => Assert.DoesNotContain("J", row.Keys));
    }

    [Fact]
    public void Refuses_a_layout_where_an_allowed_column_holds_prices()
    {
        var path = Path.Combine(Path.GetTempPath(), $"narr-{Guid.NewGuid():N}.xlsx");
        try
        {
            using (var wb = new XLWorkbook())
            {
                var ws = wb.AddWorksheet("Workbook Narrative");
                ws.Cell("F6").Value = "Floor Plan Page";
                ws.Cell("G6").Value = "Elevation, Detail, Section Plan";
                ws.Cell("H6").Value = "Unit Price $";   // pricing moved into an allowed column
                ws.Cell("K6").Value = "Area";
                ws.Cell("L6").Value = "Edge Scope Codes";
                ws.Cell("M6").Value = "EDGE -UNIT OF MEASURE";
                ws.Cell("N6").Value = "TOTAL UNIT COUNT";
                ws.Cell("A13").Value = "Dwg No";
                ws.Cell("A14").Value = "A-01";
                ws.Cell("C14").Value = "Room";
                wb.SaveAs(path);
            }
            Assert.Throws<NarrativeLayoutException>(() => new NarrativeReader(new ExcelService()).Read(path));
        }
        finally { File.Delete(path); }
    }

    private sealed class SpyExcel(Toolbox.Documents.IExcelService inner) : Toolbox.Documents.IExcelService
    {
        public List<IReadOnlyList<string>> Requested { get; } = [];
        public List<IReadOnlyDictionary<string, string>> Returned { get; } = [];
        public IReadOnlyList<IReadOnlyDictionary<string, string>> ReadRows(string path, string sheet, IReadOnlyList<string> allowedColumns, int firstRow = 1)
        {
            Requested.Add(allowedColumns);
            var rows = inner.ReadRows(path, sheet, allowedColumns, firstRow);
            Returned.AddRange(rows);
            return rows;
        }
        public IReadOnlyList<string> SheetNames(string path) => inner.SheetNames(path);
    }
}
