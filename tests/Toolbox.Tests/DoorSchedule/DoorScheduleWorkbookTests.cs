using System.Runtime.CompilerServices;
using ClosedXML.Excel;
using Toolbox.Documents.Excel;
using Toolbox.Tests.Core;
using Toolbox.Tools.DoorSchedule;
using Xunit.Abstractions;

namespace Toolbox.Tests.DoorSchedule;

internal static class GoldenHotel
{
    // Real project data: kept in the fixtures folder, never in the repo.
    private const string DataDir = @"C:\dev\Toolbox-fixtures\GoldenHotel\DoorSchedule";
    public static string JsonPath => Need(Path.Combine(DataDir, "golden-hotel.json"));
    /// <summary>What write-door-schedule.ps1 (Excel COM) produced from golden-hotel.json, 2026-12-17.</summary>
    public static string ReferencePath => Need(Path.Combine(DataDir, "golden-hotel-reference-ps1.xlsx"));
    public static DoorScheduleData Load() => DoorScheduleData.FromJson(File.ReadAllText(JsonPath));

    private static string Need(string path) => File.Exists(path) ? path
        : throw new FileNotFoundException($"Door schedule fixture missing: {path} (fixtures are kept outside the repo).");
    public const string OutDir = @"C:\dev\Toolbox-fixtures\_out\w4p2";

    public static string Write(TempDir tmp, DoorScheduleData data, out DoorScheduleWriteResult result, string name = "out.xlsx")
    {
        var path = tmp.Combine(name);
        using var t = DoorScheduleTemplate.Open();
        result = new DoorScheduleWorkbookWriter().Write(t, data, path);
        return path;
    }

    /// <summary>Copies an output for a person to look at (fixtures _out folder only; skipped when it isn't there).</summary>
    public static void Keep(string path, string name)
    {
        if (!Directory.Exists(Path.GetDirectoryName(OutDir))) return;
        Directory.CreateDirectory(OutDir);
        File.Copy(path, Path.Combine(OutDir, name), overwrite: true);
    }
}

public sealed class DoorScheduleWorkbookTests(ITestOutputHelper output)
{
    private static readonly string[] Sheets =
    [
        DoorScheduleWorkbookWriter.OpeningSheet, DoorScheduleWorkbookWriter.HardwareSheet,
        DoorScheduleWorkbookWriter.RoughSheet, DoorScheduleWorkbookWriter.CountsSheet, DoorScheduleWorkbookWriter.UnitMatrixSheet,
    ];

    private static string Show(IXLCell c, bool cached)
    {
        var v = c.HasFormula && cached ? c.CachedValue : c.Value;
        return v.IsDateTime ? v.GetDateTime().ToString("M/d/yyyy") : v.IsNumber ? v.GetNumber().ToString("0.###") : v.ToString();
    }

    [Fact]
    public void Golden_Hotel_matches_the_PowerShell_writer_cell_for_cell()
    {
        using var tmp = new TempDir("doors-golden");
        var path = GoldenHotel.Write(tmp, GoldenHotel.Load(), out var res);
        GoldenHotel.Keep(path, "GoldenHotel - Door Schedule (C# writer).xlsx");
        foreach (var w in res.Warnings) output.WriteLine("warning: " + w);
        Assert.Equal(32, res.Doors);
        Assert.Equal(33, res.Slabs);
        Assert.Equal(6, res.Types);

        // our formula values are evaluated by ClosedXML; the reference holds the values Excel cached
        using var mine = new XLWorkbook(path);
        using var refWb = new XLWorkbook(GoldenHotel.ReferencePath);
        var diffs = new List<string>();
        foreach (var name in Sheets)
        {
            var a = refWb.Worksheet(name);
            var b = mine.Worksheet(name);
            var addresses = a.CellsUsed(XLCellsUsedOptions.Contents).Select(c => c.Address.ToString()!)
                .Union(b.CellsUsed(XLCellsUsedOptions.Contents).Select(c => c.Address.ToString()!)).ToList();
            foreach (var addr in addresses)
            {
                var ca = a.Cell(addr);
                var cb = b.Cell(addr);
                var fa = ca.HasFormula ? ca.FormulaA1 : "";
                var fb = cb.HasFormula ? cb.FormulaA1 : "";
                if (fa != fb) diffs.Add($"{name}!{addr} formula: ref '{fa}' vs ours '{fb}'");
                else if (Show(ca, true) != Show(cb, false)) diffs.Add($"{name}!{addr} value: ref '{Show(ca, true)}' vs ours '{Show(cb, false)}'");
            }
            Assert.Equal(a.PageSetup.PrintAreas.Select(p => p.RangeAddress.ToString()), b.PageSetup.PrintAreas.Select(p => p.RangeAddress.ToString()));
            var ma = a.MergedRanges.Select(m => m.RangeAddress.ToString()).Order().ToList();
            var mb = b.MergedRanges.Select(m => m.RangeAddress.ToString()).Order().ToList();
            if (!ma.SequenceEqual(mb)) diffs.Add($"{name} merges differ: ref-only {string.Join(",", ma.Except(mb))}; ours-only {string.Join(",", mb.Except(ma))}");
        }
        foreach (var d in diffs) output.WriteLine(d);
        Assert.Empty(diffs);
    }

    [Fact]
    public void Formulas_have_no_errors_and_reference_existing_ranges()
    {
        using var tmp = new TempDir("doors-verify");
        var path = GoldenHotel.Write(tmp, GoldenHotel.Load(), out _);
        var problems = DoorScheduleWorkbookWriter.Verify(path, out var count, out var evaluated);
        output.WriteLine($"{count} formulas, {evaluated} evaluated");
        Assert.Empty(problems);
        Assert.True(count > 150, $"only {count} formulas");
        Assert.Equal(count, evaluated);

        using var wb = new XLWorkbook(path);
        var hs = wb.Worksheet(DoorScheduleWorkbookWriter.HardwareSheet);
        Assert.Equal("13 OPENINGS (per Opening Schedule)", hs.Cell("E8").Value.ToString());
        Assert.Equal(93, hs.Cell("B48").Value.GetNumber());
        var os = wb.Worksheet(DoorScheduleWorkbookWriter.OpeningSheet);
        Assert.Equal(33, os.Cell("L22").Value.GetNumber());
        Assert.Equal(32, os.Cell("N22").Value.GetNumber());
        Assert.Equal("L2A", os.Cell("E26").Value.ToString());
        Assert.True(wb.FullCalculationOnLoad);
    }

    [Fact]
    public void More_sets_than_template_blocks_adds_blocks_and_fewer_removes_them()
    {
        using var tmp = new TempDir("doors-blocks");
        var data = GoldenHotel.Load();
        // six numbered sets + one extra block = 7 blocks (template has 4)
        for (int i = 4; i <= 6; i++)
        {
            data.Sets.Add(new HardwareSetBlock
            {
                Set = $"#{i}", Title = $"HARDWARE SET #{i}", Subtitle = $"TEST {i}",
                Items = Enumerable.Range(1, i).Select(n => new HardwareItem { Qty = "1", Desc = $"Item {i}.{n}", Catalog = "C" + n, Finish = "626" }).ToList(),
            });
            data.Doors.Add(data.Doors[0] with { Door = $"90{i}A", Hw = $"#{i}" });
        }
        var path = GoldenHotel.Write(tmp, data, out var res, "seven.xlsx");
        Assert.Empty(DoorScheduleWorkbookWriter.Verify(path, out _, out _));
        using (var wb = new XLWorkbook(path))
        {
            var hs = wb.Worksheet(DoorScheduleWorkbookWriter.HardwareSheet);
            var titles = DoorScheduleWorkbookWriter_Titles(hs);
            Assert.Equal(7, titles.Count);
            Assert.Equal(["HARDWARE SET #1", "HARDWARE SET #2", "HARDWARE SET #3", "HARDWARE SET #4", "HARDWARE SET #5", "HARDWARE SET #6", "EXISTING DOORS - LEVER REPLACEMENT"],
                titles.Select(t => hs.Cell(t, 2).GetString()));
            // block #6 lists its six items in order with the notes column merged G:I
            int t6 = titles[5];
            Assert.Equal(Enumerable.Range(1, 6).Select(n => $"Item 6.{n}"), Enumerable.Range(0, 6).Select(i => hs.Cell(t6 + 3 + i, 3).GetString()));
            Assert.All(Enumerable.Range(0, 6), i => Assert.Equal("G" + (t6 + 3 + i) + ":I" + (t6 + 3 + i), hs.Cell(t6 + 3 + i, 7).MergedRange()!.RangeAddress.ToString()));
            Assert.Equal("1 OPENINGS (per Opening Schedule)", hs.Cell(t6 + 1, 5).Value.ToString());
            Assert.Contains(hs.PageSetup.PrintAreas, p => p.RangeAddress.FirstAddress.ColumnLetter == "B" && p.RangeAddress.FirstAddress.RowNumber == 1 && p.RangeAddress.LastAddress.RowNumber > 62);
        }

        // one set only: blocks removed down to 1
        var one = GoldenHotel.Load();
        one.Sets.RemoveRange(1, 2);
        one.ExtraBlocks.Clear();
        one.Doors = one.Doors.Where(d => d.Hw == "#1").ToList();
        var p1 = GoldenHotel.Write(tmp, one, out _, "one.xlsx");
        Assert.Empty(DoorScheduleWorkbookWriter.Verify(p1, out _, out _));
        using var w1 = new XLWorkbook(p1);
        Assert.Single(DoorScheduleWorkbookWriter_Titles(w1.Worksheet(DoorScheduleWorkbookWriter.HardwareSheet)));
    }

    private static List<int> DoorScheduleWorkbookWriter_Titles(IXLWorksheet hs)
    {
        int s = Enumerable.Range(1, 400).First(i => hs.Cell(i, 2).GetString() == "QTY (EA)");
        return Enumerable.Range(1, s - 1).Where(i => hs.Cell(i, 2).GetString().Length > 0 && hs.Cell(i + 2, 2).GetString() == "QTY").ToList();
    }

    [Fact]
    public void Warns_about_long_text_and_orphan_sets_and_refuses_too_many_doors()
    {
        using var tmp = new TempDir("doors-warn");
        var data = GoldenHotel.Load();
        data.Doors[0] = data.Doors[0] with { Location = "Bathroom Passage Door", Hw = "#9" };
        data.Sets[0].Items[0] = data.Sets[0].Items[0] with { Desc = "Hinge 4.5x4.5 3-knuckle full mortise ball bearing", Note = new string('x', 60) };
        GoldenHotel.Write(tmp, data, out var res);
        Assert.Contains(res.Warnings, w => w.Contains("200A") && w.Contains("may clip"));
        Assert.Contains(res.Warnings, w => w.Contains("Long item description"));
        Assert.Contains(res.Warnings, w => w.Contains("Long note"));
        Assert.Contains(res.Warnings, w => w.Contains("no block") && w.Contains("200A"));

        var many = GoldenHotel.Load();
        many.Doors = Enumerable.Range(0, 141).Select(i => many.Doors[0] with { Door = "D" + i }).ToList();
        Assert.Throws<InvalidOperationException>(() => GoldenHotel.Write(tmp, many, out _, "many.xlsx"));
    }

    [Theory]
    [InlineData("3'-0\"", 36.0)]
    [InlineData("2'-10\"", 34.0)]
    [InlineData("7'-1 1/2\"", 85.5)]
    [InlineData("VIF", null)]
    public void Feet_inches_parse(string s, double? inches) => Assert.Equal(inches, DoorScheduleMath.ToInches(s));

    [Theory]
    [InlineData(38, "3'-2\"")]
    [InlineData(85.5, "7'-1 1/2\"")]
    [InlineData(74, "6'-2\"")]
    public void Feet_inches_format(double inches, string s) => Assert.Equal(s, DoorScheduleMath.FromInches(inches));

    [Theory]
    [InlineData("#1", "#1")]
    [InlineData("1", "#1")]
    [InlineData("SET 2", "#2")]
    [InlineData("HW-03", "#3")]
    [InlineData("Hardware Set #12", "#12")]
    [InlineData("PASSAGE SET", null)]
    [InlineData("", null)]
    public void Set_names_normalize(string raw, string? set) => Assert.Equal(set, DoorScheduleMath.NormalizeSet(raw));

    [Fact]
    public void Rough_openings_derive_like_the_script()
    {
        var ros = DoorScheduleMath.DeriveRoughOpenings(GoldenHotel.Load().Doors);
        Assert.Equal(["Wood single (26)", "Wood single (3)", "HM frame (1)", "Wood single (2)"], ros.Select(r => r.Desc));
        Assert.Equal("3'-2\"", ros[0].RoWidth);
        Assert.Equal("7'-1 1/2\"", ros[0].RoHeight);
        Assert.Equal("Per frame mfr", ros[2].RoWidth);
    }
}
