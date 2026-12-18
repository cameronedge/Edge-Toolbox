using ClosedXML.Excel;
using Toolbox.Core;
using Toolbox.Documents.Excel;
using Toolbox.Tools.Materials;

namespace Toolbox.Tests.Excel;

public class MaterialsWorkbookWriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "toolbox-w4-tests", Guid.NewGuid().ToString("N"));
    public MaterialsWorkbookWriterTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static readonly MaterialsList Sample = new(
        [
            new("WD-1004", "PLAIN SLICED WHITE OAK - DINESEN INVISIBLE OIL FINISH TMAS"),
            new("LQ-1000", "FORMICA 7966-90 NEW BURGUNDY HIGH GLOSS LAMINATE (VE-07)"),
            new("WB-02", "PAINT GRADE WOOD BASE - 4\" H (PAINT BY OTHERS)"),
            new("MT-1001", "DECOMETAL BRASS METAL LAMINATE - SATIN (VE-13), SOLID BRASS - A VERY LONG DESCRIPTION THAT KEEPS GOING SO IT HAS TO WRAP ONTO A SECOND LINE"),
        ],
        [
            new("AHD-01", "EA", "CABINET HARDWARE - PLEASE SPECIFY"),
            new("AHD-02", "EA", "MOCKETT DP3A 3\" TAB PULL - MATTE BLACK"),
        ]);

    [Fact]
    public void Fills_template_tabs_columns_and_row_heights()
    {
        var dest = Path.Combine(_dir, "out.xlsx");
        using var tpl = MaterialsPrompts.OpenTemplate();
        var res = new MaterialsWorkbookWriter().Write(tpl, Sample, new HouseRules(), dest);
        Assert.Empty(res.Warnings);

        using var wb = new XLWorkbook(dest);
        var m = wb.Worksheet("Materials");
        Assert.Equal("TAG", m.Cell(1, 1).GetString());
        Assert.Equal("DESC.", m.Cell(1, 2).GetString());
        Assert.Equal("WD-1004", m.Cell(2, 1).GetString());
        Assert.Equal("LQ-1000", m.Cell(3, 1).GetString());
        Assert.Equal(20, m.Row(1).Height);
        Assert.Equal(20, m.Row(2).Height);
        Assert.Equal(30, m.Row(5).Height); // long MT-1001 wraps
        Assert.True(m.Cell(5, 2).Style.Alignment.WrapText);

        var h = wb.Worksheet("Hardware");
        Assert.Equal(["TAG", "", "U/M", "DESC.", "MAT'L #"], Enumerable.Range(1, 5).Select(c => h.Cell(1, c).GetString()));
        Assert.Equal("AHD-02", h.Cell(3, 1).GetString());
        Assert.Equal("", h.Cell(3, 2).GetString());   // qty blank
        Assert.Equal("EA", h.Cell(3, 3).GetString());
        Assert.Equal("MOCKETT DP3A 3\" TAB PULL - MATTE BLACK", h.Cell(3, 4).GetString());
        Assert.Equal("", h.Cell(3, 5).GetString());   // MAT'L # never filled
        Assert.Equal(20, h.Row(3).Height);
    }

    [Fact]
    public void Users_qty_and_matl_number_survive_a_rewrite()
    {
        var first = Path.Combine(_dir, "first.xlsx");
        var list = new MaterialsList([], [new("AHD-01", "EA", "CABINET HARDWARE - PLEASE SPECIFY", Qty: "12", MatlNo: "M-100200"), new("AHD-02", "EA", "TAB PULL")]);
        using (var tpl = MaterialsPrompts.OpenTemplate()) new MaterialsWorkbookWriter().Write(tpl, list, new HouseRules(), first);
        // read it back the way a revision does, and write it again
        var rows = MaterialsWorkbookReader.Read(new ExcelService(), first);
        var second = Path.Combine(_dir, "second.xlsx");
        using (var tpl = MaterialsPrompts.OpenTemplate()) new MaterialsWorkbookWriter().Write(tpl, MaterialsReview.ToList(rows), new HouseRules(), second);
        using var wb = new XLWorkbook(second);
        var h = wb.Worksheet("Hardware");
        Assert.Equal("12", h.Cell(2, 2).GetString());
        Assert.Equal("M-100200", h.Cell(2, 5).GetString());
        Assert.Equal("", h.Cell(3, 2).GetString());
        Assert.Equal("", h.Cell(3, 5).GetString());
    }

    [Fact]
    public void Never_overwrites_the_destination()
    {
        var dest = Path.Combine(_dir, "exists.xlsx");
        File.WriteAllText(dest, "keep me");
        using var tpl = MaterialsPrompts.OpenTemplate();
        Assert.Throws<IOException>(() => new MaterialsWorkbookWriter().Write(tpl, Sample, new HouseRules(), dest));
        Assert.Equal("keep me", File.ReadAllText(dest));
    }

    [Fact]
    public void House_rule_warnings_match_the_powershell_guard_rails()
    {
        var bad = new MaterialsList(
            [
                new("WD-1", "PLAIN SLICED OAK - CUSTOM STAIN"),   // oak species + TMAS
                new("PT-1", "SHERWIN WILLIAMS SW 7029"),          // paint tag without PBO
                new("X-1", "SOMETHING TBD"),                       // TBD
                new("X-1", "DUPLICATE"),
            ],
            [new("HW-1", "", "PULL")]);                            // empty U/M
        var w = MaterialsHouseRuleChecker.Check(bad, new HouseRules());
        Assert.Contains(w, x => x.Tag == "WD-1" && x.Message.Contains("oak species"));
        Assert.Contains(w, x => x.Tag == "WD-1" && x.Message.Contains("TMAS"));
        Assert.Contains(w, x => x.Tag == "PT-1" && x.Message.Contains("PAINT BY OTHERS"));
        Assert.Contains(w, x => x.Tag == "X-1" && x.Message.Contains("TBD"));
        Assert.Contains(w, x => x.Tag == "X-1" && x.Message.Contains("duplicate"));
        Assert.Contains(w, x => x.Tag == "HW-1" && x.Message.Contains("U/M"));

        // Project overrides switch rules off.
        var relaxed = new HouseRules { RequireOakSpecies = false, StainTmas = false, PaintByOthers = false };
        var w2 = MaterialsHouseRuleChecker.Check(bad, relaxed);
        Assert.DoesNotContain(w2, x => x.Message.Contains("oak") || x.Message.Contains("TMAS") || x.Message.Contains("PAINT"));
    }

    [Theory]
    [InlineData("SHORT DESC", false)]
    [InlineData("PLAIN SLICED WHITE OAK - DINESEN INVISIBLE OIL FINISH TMAS", false)]
    [InlineData("A\nB", true)]
    public void Wrap_estimate(string text, bool wraps) => Assert.Equal(wraps, MaterialsWorkbookWriter.Wraps(text, 100));

    /// <summary>
    /// Regression on the WACC fixture: rebuild the list from the approved _Assets entry DWG names
    /// (TAG + description, with the file-name substitutions undone) and write it to _out\w4.
    /// </summary>
    [Fact]
    public void Writes_wacc_list_from_entry_dwg_names()
    {
        var assets = @"C:\dev\Toolbox-fixtures\WACC\Drafting\1 Shop CAD Files\_Assets";
        if (!Directory.Exists(assets)) return; // fixtures not on this machine
        static (string Tag, string Desc) Split(string file)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            int sp = name.IndexOf(' ');
            var desc = name[(sp + 1)..].Replace("IN ", "\" ").Replace(" W- ", " W/ ");
            if (desc.EndsWith("IN")) desc = desc[..^2] + "\"";
            return (name[..sp], desc);
        }
        var mats = Directory.GetFiles(Path.Combine(assets, "Finishes"), "*.dwg").Where(f => !Path.GetFileName(f).StartsWith('_'))
            .Select(Split).Select(t => new MaterialRow(t.Tag, t.Desc)).ToList();
        var hw = Directory.GetFiles(Path.Combine(assets, "Hardware"), "*.dwg").Where(f => !Path.GetFileName(f).StartsWith('_'))
            .Select(Split).Select(t => new HardwareRow(t.Tag, "EA", t.Desc)).ToList();

        var outDir = @"C:\dev\Toolbox-fixtures\_out\w4";
        Directory.CreateDirectory(outDir);
        var dest = Path.Combine(outDir, $"WACC Millwork Materials (test {DateTime.Now:yyyyMMdd-HHmmss-fff}).xlsx");
        using var tpl = MaterialsPrompts.OpenTemplate();
        var res = new MaterialsWorkbookWriter().Write(tpl, new MaterialsList(mats, hw), new HouseRules(), dest);
        Assert.Equal(20, res.MaterialRows);
        Assert.Equal(35, res.HardwareRows); // AHD-01, AHD-02, HW-01..HW-32, HW-99
        // The approved WACC names already follow the house rules.
        Assert.DoesNotContain(res.Warnings, w => w.Message.Contains("TBD") || w.Message.Contains("PAINT") || w.Message.Contains("oak"));
    }
}
