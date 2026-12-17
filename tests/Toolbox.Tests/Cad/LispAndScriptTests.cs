using System.Text;
using Toolbox.Documents.Cad;

namespace Toolbox.Tests.Cad;

public sealed class LispAndScriptTests
{
    [Theory]
    [InlineData("ABC", "\"ABC\"")]
    [InlineData("3/4\" MDF", "\"3/4\\\" MDF\"")]
    [InlineData(@"C:\a\b.dwg", "\"C:\\\\a\\\\b.dwg\"")]
    [InlineData("90°", "\"90\\\\U+00B0\"")]
    [InlineData("a\nb", "\"a b\"")]
    public void Str_EscapesLikeTheSkill(string input, string expected) => Assert.Equal(expected, Lisp.Str(input));

    [Fact]
    public void NaturalKey_SortsNumbersByValue()
    {
        var names = new[] { "HW-10 X", "HW-2 Y", "HW-100 Z", "HW-99 W", "AHD-01 A", "hw-1 lower" };
        var sorted = names.OrderBy(Lisp.NaturalKey, StringComparer.Ordinal).ToArray();
        Assert.Equal(["AHD-01 A", "hw-1 lower", "HW-2 Y", "HW-10 X", "HW-99 W", "HW-100 Z"], sorted);
    }

    [Fact]
    public void XrefName_DropsCharactersAutoCadRejects()
    {
        Assert.Equal("MT-1001 DECOMETAL BRASS METAL LAMINATE - SATIN (VE-13) SOLID BRASS",
            Lisp.XrefName("MT-1001 DECOMETAL BRASS METAL LAMINATE - SATIN (VE-13), SOLID BRASS"));
        Assert.Equal("MEL-1 ARAUCO WHITE MELAMINE #W100", Lisp.XrefName("MEL-1 ARAUCO WHITE MELAMINE #W100"));
    }

    // Expected names are real WACC _Assets entry files made by the PowerShell skill.
    [Theory]
    [InlineData("MT-1003", "DECOMETAL STEEL W/ BLACK PATINA METAL LAMINATE (VE-08)", "MT-1003 DECOMETAL STEEL W- BLACK PATINA METAL LAMINATE (VE-08)")]
    [InlineData("MDF-1", "NATIONAL WOOD PRODUCTS NAUF MDF - 3/4\"", "MDF-1 NATIONAL WOOD PRODUCTS NAUF MDF - 3-4IN")]
    [InlineData("HW-02", "HETTICH 9071226 SENSYS SOFT-CLOSE HINGE W/ PRESS-IN DOWELS - 110 DEG", "HW-02 HETTICH 9071226 SENSYS SOFT-CLOSE HINGE W- PRESS-IN DOWELS")]
    [InlineData("HW-10", "A&M C-21 IN-WALL CONCEALED COUNTERTOP BRACKET - 21\" X 18\"", "HW-10 A&M C-21 IN-WALL CONCEALED COUNTERTOP BRACKET - 21IN X 18IN")]
    [InlineData("WB-02", "PAINT GRADE WOOD BASE - 4\" H (PAINT BY OTHERS)", "WB-02 PAINT GRADE WOOD BASE - 4IN H (PAINT BY OTHERS)")]
    public void EntryFileName_MatchesSkillOutput(string tag, string desc, string expected) =>
        Assert.Equal(expected, Lisp.EntryFileName(tag, desc));

    [Fact]
    public void EntryFileName_NoDanglingConnector()
    {
        // cut at 60 chars would end on "... FOR" / "... X": the connector is dropped
        var n = Lisp.EntryFileName("HW-99", "SOME LONG HARDWARE DESCRIPTION WITH A BRACKET THAT IS MEANT FOR WALL USE");
        Assert.DoesNotMatch(@"\s(FOR|X|W|AND|TO|OF|AT|WITH)$", n);
    }

    [Fact]
    public void FileNames_DuplicatesNumbered()
    {
        var w = new ScheduleEntryWriter(new FakeRunner());
        var names = w.FileNames([new("PL-1", "WHITE"), new("PL-1", "WHITE"), new("PL-1", "WHITE")]);
        Assert.Equal(["PL-1 WHITE.dwg", "PL-1 WHITE (2).dwg", "PL-1 WHITE (3).dwg"], names);
    }

    [Fact]
    public void AttributeValues_HardwareUnitGetsPeriod_BlankMatlKeepsPlaceholder()
    {
        var v = ScheduleEntryWriter.AttributeValues(ScheduleKind.Hardware, new("HW-01", "PULL", "EA", null));
        Assert.Equal(["TAG", "DESCRIPTION", "U/M"], v.Select(p => p.Key).ToArray());
        Assert.Equal("EA.", v[2].Value);
        var f = ScheduleEntryWriter.AttributeValues(ScheduleKind.Finish, new("WD-1", "OAK", "EA", "M-1"));
        Assert.Equal(2, f.Count);
    }

    [Fact]
    public void EntryScript_IsAsciiAndSavesEachRow()
    {
        var s = ScheduleEntryWriter.BuildScript(ScheduleKind.Finish,
            [(new("WD-1", "WHITE OAK 1/2\" ½"), @"C:\w\Finishes\a.dwg"), (new("WD-2", "B"), @"C:\w\Finishes\b.dwg")]);
        Assert.All(s, c => Assert.True(c < 127));
        Assert.Contains("(s2d-wrap 4.4576)", s);
        Assert.Contains("\"C:/w/Finishes/a.dwg\"", s);
        Assert.Contains("\\\\U+00BD", s);
        Assert.Equal(2, s.Split('\n').Count(l => l.Contains("_.SAVEAS")));
        Assert.EndsWith("(command \"_.QUIT\" \"_Y\")\r\n", s);
        Assert.DoesNotContain("\n\n", s.Replace("\r", ""));
    }

    [Fact]
    public void PopulateScript_RowSlotsAndRelativePaths()
    {
        var p = new SchedulePopulator(new FakeRunner());
        var s = p.BuildScript("Finishes", [@"C:\w\Finishes\A-1 X, Y.dwg", @"C:\w\Finishes\A-2 Z.dwg"]);
        Assert.Contains("(setvar \"REFPATHTYPE\" 1)", s);
        Assert.Contains("(psc-detach \"Finishes\")", s);
        Assert.Contains("\"A-1 X Y=C:\\\\w\\\\Finishes\\\\A-1 X, Y.dwg\" \"0,-0.53125\"", s);
        Assert.Contains("\"0,-0.821701\"", s);
        Assert.Contains("(setvar \"CANNOSCALE\" \"1:1\")", s);
        Assert.Contains("PSC\" \"#row 2 \"", s);
    }

    [Fact]
    public void EntryFiles_NaturalOrder_SkipsTemplates()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tbx-tests", "ef-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var n in new[] { "HW-10 a.dwg", "HW-2 b.dwg", "_Template Hardware Schedule Entry.dwg", "HW-1 c.bak" })
                File.WriteAllText(Path.Combine(dir, n), "");
            Assert.Equal(["HW-2 b.dwg", "HW-10 a.dwg"], SchedulePopulator.EntryFiles(dir).Select(p => Path.GetFileName(p)).ToArray());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Decode_HandlesUtf16WithNuls()
    {
        var bytes = Encoding.Unicode.GetBytes("Command: PSC#row 1 OK\r\n");
        Assert.Contains("PSC#row 1 OK", CoreConsoleRunner.Decode(bytes));
        Assert.Equal("abc", CoreConsoleRunner.Decode("a\0b\bc"u8.ToArray()));
    }

    [Fact]
    public async Task Runner_RejectsNonAsciiScript()
    {
        var exe = Toolbox.Core.AutoCadLocator.FindCoreConsole();
        if (exe is null) return;
        var r = new CoreConsoleRunner(exe);
        await Assert.ThrowsAsync<ArgumentException>(() => r.RunScriptAsync(null, "(princ \"½\")", Path.GetTempPath()));
    }

    private sealed class FakeRunner : Toolbox.Documents.ICadRunner
    {
        public bool IsAvailable => true;
        public Task<Toolbox.Documents.CadRunResult> RunScriptAsync(string? dwg, string scriptText, string workFolder, CancellationToken ct = default) =>
            Task.FromResult(new Toolbox.Documents.CadRunResult(true, "", []));
    }
}
