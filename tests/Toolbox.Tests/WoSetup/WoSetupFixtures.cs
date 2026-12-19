using System.IO.Compression;
using System.Security.Cryptography;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using Toolbox.Claude;
using Toolbox.Core;
using Toolbox.Tools;
using Toolbox.Tools.WoSetup;

namespace Toolbox.Tests.WoSetup;

/// <summary>Synthetic narratives (always available) and the scrubbed real ones (skipped when missing).</summary>
internal static class WoFixtures
{
    public const string Root = @"C:\dev\Toolbox-fixtures\WoSetup";
    public static string Golden => Path.Combine(Root, "Golden Hotel Narrative.xlsx");
    public static string GoldenAssigned => Path.Combine(Root, "Golden Hotel Narrative - assigned.xlsx");
    public static string Wacc => Path.Combine(Root, "Waldorf Astoria Narrative.xlsx");
    public static string WaccAssigned => Path.Combine(Root, "Waldorf Astoria Narrative - assigned.xlsx");
    public static bool Have => new[] { Golden, GoldenAssigned, Wacc, WaccAssigned }.All(File.Exists);

    public const double Sentinel = 987654.5;
    public const string Accounting = "_(\"$\"* #,##0.00_);_(\"$\"* (#,##0.00);_(\"$\"* \"-\"??_);_(@_)";

    // A 1x1 PNG, standing in for the narrative's logo.
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    /// <summary>Narrative rows of the synthetic workbook: (row, A when assigned, C, has data).</summary>
    public static readonly (int Row, string Wo, string Desc, bool Data)[] Rows =
    [
        (14, "", "Lobby - East", false),
        (15, "A-01", "Concierge - G100", false),
        (16, "A-01", "WD-1000 Wall Paneling", true),
        (17, "A-01", "MT-1000 Metal Base", true),
        (18, "A-02", "Front Desk", false),
        (19, "A-02", "$500 allowance desk top", true),
        (20, "NA", "Owner supplied vanity, install only", true),
        (21, "", "Notes: Clarifications/Specific Inclusions and Exclusions", false),
        (22, "", "Pricing valid for 30 days", true),
    ];

    /// <summary>
    /// A narrative workbook like the real ones. <paramref name="legacy"/>: the WACC builder (no WO Type, one column left,
    /// data from row 6, no dates). <paramref name="assigned"/>: column A, builder rows A-01/A-02 and WorkOrders rows filled.
    /// <paramref name="refError"/>: the A-02 builder row has a #REF! criteria. <paramref name="templateRows"/>: formula rows
    /// with no WO below the data (as the real templates have).
    /// </summary>
    public static string Synthetic(string dir, bool legacy = false, bool assigned = false, bool refError = false, int templateRows = 0,
        string budgetTitle = "Edge- Submittals and Shop Drawings/Mockup/Closeout")
    {
        var path = Path.Combine(dir, $"Test Narrative {Guid.NewGuid():N}"[..22] + ".xlsx");
        using var wb = new XLWorkbook();
        wb.AddWorksheet("Legend").Cell("A9").Value = "Column color explanation";
        var job = wb.AddWorksheet("JobDetails");
        job.Cell("A1").Value = "Opportunity/Project Name"; job.Cell("A2").Value = "Test Project";
        job.Cell("L1").Value = "Total Contract Value (Opportunity)"; job.Cell("L2").Value = Sentinel;
        var wo = wb.AddWorksheet("WorkOrders");
        var b = wb.AddWorksheet("Drafting WO Builder");
        var n = wb.AddWorksheet("Workbook Narrative");

        // ---- narrative
        n.Cell("C2").Value = "Edge Construction Specialties";
        n.AddPicture(new MemoryStream(Png)).MoveTo(n.Cell("C3")).Name = "Current Logo";
        var titles = new Dictionary<string, string>
        {
            ["C"] = "PROJECT", ["F"] = "Floor Plan Page", ["G"] = "Elevation, Detail, Section Plan", ["H"] = "Furnished with Tax @ Rate below",
            ["I"] = "Installed with accepted deliveries and stocking", ["J"] = "Total All Bldgs", ["K"] = "Area", ["L"] = "Edge Scope Codes",
            ["M"] = "EDGE -UNIT OF MEASURE", ["N"] = "TOTAL UNIT COUNT", ["O"] = "Unit labor Cost", ["T"] = "Sub Total Onsite Labor",
            ["AE"] = "Supply", ["AQ"] = budgetTitle, ["BC"] = "PROJECT TOTAL",
        };
        foreach (var (c, v) in titles) n.Cell(6, c).Value = v;
        n.Cell("A13").Value = "Dwg No"; n.Cell("B13").Value = "Prod No";
        foreach (var (row, a, desc, data) in Rows)
        {
            if (assigned && a.Length > 0) n.Cell(row, "A").Value = a;
            n.Cell(row, "C").Value = desc;
            if (!data || row == 22) continue;
            n.Cell(row, "F").Value = "A710"; n.Cell(row, "G").Value = "1/A730"; n.Cell(row, "H").Value = "$100/ea furnish";
            n.Cell(row, "K").Value = "G100"; n.Cell(row, "L").Value = "WD-1000 Wall Paneling"; n.Cell(row, "M").Value = "SF"; n.Cell(row, "N").Value = 12;
            foreach (var pc in new[] { "J", "O", "T", "AE", "AQ", "BC" })
            {
                n.Cell(row, pc).Value = Sentinel;
                n.Cell(row, pc).Style.NumberFormat.Format = Accounting;
            }
        }

        // ---- builder
        string[] heads = legacy
            ? ["Dwg No", "Description", "Eng Budget", "Bud Eng Hours", "Adj Eng Hours", "General", "Submittal", "Redline/FD", "Material Cost", "Revenue", "Install Cost", "Install Hours"]
            : ["WO Type", "Dwg No", "Description", "Eng Budget", "Bud Eng Hours", "Adj Eng Hours", "General", "Submittal", "Redline/FD", "Material Cost", "Revenue", "Install Cost", "Install Hours", "", "Submit Date", "Ship Date"];
        string Col(string title) => XLHelper.GetColumnLetterFromNumber(Array.IndexOf(heads, title) + 1);
        for (int i = 0; i < heads.Length; i++) if (heads[i].Length > 0) b.Cell(3, i + 1).Value = heads[i];
        b.Cell(1, Col("Bud Eng Hours")).Value = "DRAFTING WOs";
        foreach (var t in new[] { "Bud Eng Hours", "General", "Submittal", "Redline/FD", "Install Hours" }) b.Cell(2, Col(t)).Value = Sentinel;
        string[] sums = ["Eng Budget", "Bud Eng Hours", "Adj Eng Hours", "General", "Submittal", "Redline/FD", "Material Cost", "Revenue", "Install Cost", "Install Hours"];
        int first = legacy ? 6 : 5;
        foreach (var t in sums) b.Cell(4, Col(t)).FormulaA1 = $"SUM({Col(t)}5:{Col(t)}12)";
        string dwg = Col("Dwg No");
        void Formulas(int r, bool broken)
        {
            string crit = broken ? "'Drafting WO Builder'!#REF!" : $"'Drafting WO Builder'!{dwg}{r}";
            string Sumif(string src) => $"SUMIF('Workbook Narrative'!$A$14:$A$350,{crit},'Workbook Narrative'!${src}$14:${src}$350)";
            b.Cell(r, Col("Eng Budget")).FormulaA1 = Sumif("AQ");
            b.Cell(r, Col("Bud Eng Hours")).FormulaA1 = $"{Col("Eng Budget")}{r}/${Col("Bud Eng Hours")}$2";
            foreach (var t in new[] { "General", "Submittal", "Redline/FD" }) b.Cell(r, Col(t)).FormulaA1 = $"{Col("Adj Eng Hours")}{r}*${Col(t)}$2";
            b.Cell(r, Col("Material Cost")).FormulaA1 = Sumif("AE");
            b.Cell(r, Col("Revenue")).FormulaA1 = Sumif("BC");
            b.Cell(r, Col("Install Cost")).FormulaA1 = Sumif("T");
            b.Cell(r, Col("Install Hours")).FormulaA1 = $"{Col("Install Cost")}{r}/${Col("Install Hours")}$2";
        }
        int next = first;
        if (assigned)
        {
            foreach (var (no, desc) in new[] { ("A-01", "Concierge - G100"), ("A-02", "Front Desk") })
            {
                if (!legacy) b.Cell(next, "A").Value = "Draft & Prod";
                b.Cell(next, dwg).Value = no; b.Cell(next, Col("Description")).Value = desc;
                b.Cell(next, Col("Adj Eng Hours")).Value = no == "A-01" ? 4.5 : 6;
                Formulas(next, refError && no == "A-02");
                next++;
            }
        }
        for (int i = 0; i < templateRows; i++, next++) Formulas(next, false);

        // ---- WorkOrders
        string[] woHeads = ["Opportunity/Project Name", "Work Order Name", "Work Order Status", "Work Order Type", "Cost", "Revenue", "End Date",
            "Legacy Work Order Number", "Submittal Drafting", "Drafting Rework", "<Labor name 3>"];
        for (int i = 0; i < woHeads.Length; i++) wo.Cell(1, i + 1).Value = woHeads[i];
        int woLast = 2;
        if (assigned)
            for (int i = 0; i < 2; i++)
            {
                int r = 2 + i, br = first + i;
                wo.Cell(r, "A").Value = "Test Project";
                wo.Cell(r, "B").FormulaA1 = $"'Drafting WO Builder'!{dwg}{br} & \" - \" & 'Drafting WO Builder'!{Col("Description")}{br}";
                wo.Cell(r, "C").Value = "Open"; wo.Cell(r, "D").Value = "Drafting";
                wo.Cell(r, "E").Value = Sentinel; wo.Cell(r, "F").Value = Sentinel;
                if (!legacy) wo.Cell(r, "G").FormulaA1 = $"'Drafting WO Builder'!{Col("Submit Date")}{br}";
                wo.Cell(r, "I").FormulaA1 = $"'Drafting WO Builder'!{Col("Submittal")}{br}";
                wo.Cell(r, "J").FormulaA1 = $"'Drafting WO Builder'!{Col("Redline/FD")}{br}";
                woLast = r;
            }
        wo.Range($"B1:K{woLast}").CreateTable("Table2");
        wb.SaveAs(path);
        return path;
    }

    // ------------------------------------------------------------------ helpers

    public static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>Part name Ã¢â€ â€™ bytes of every zip entry.</summary>
    public static Dictionary<string, byte[]> Parts(string path)
    {
        using var z = ZipFile.OpenRead(path);
        return z.Entries.ToDictionary(e => e.FullName.TrimStart('/'), e =>
        {
            using var s = e.Open();
            using var m = new MemoryStream();
            s.CopyTo(m);
            return m.ToArray();
        }, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The parts WO Setup may change: workbook.xml, the three edited sheets, the WorkOrders table, the calc chain.</summary>
    public static HashSet<string> EditableParts(string path)
    {
        using var doc = SpreadsheetDocument.Open(path, false);
        var wb = doc.WorkbookPart!;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "xl/workbook.xml", "xl/calcChain.xml" };
        foreach (var s in wb.Workbook.Sheets!.Elements<DocumentFormat.OpenXml.Spreadsheet.Sheet>())
        {
            if (s.Name?.Value is not ("Workbook Narrative" or "Drafting WO Builder" or "WorkOrders")) continue;
            var part = (WorksheetPart)wb.GetPartById(s.Id!);
            set.Add(part.Uri.ToString().TrimStart('/'));
            if (s.Name.Value == "WorkOrders") foreach (var t in part.TableDefinitionParts) set.Add(t.Uri.ToString().TrimStart('/'));
        }
        return set;
    }

    public static (ToolRunContext Ctx, Scope Log) Context(string dir, string narrative, IToolHost host)
    {
        var project = new ProjectContext(Path.Combine(dir, "Project"));
        project.EnsureStandardFolders();
        var log = new Scope();
        var work = Path.Combine(dir, "work");
        Directory.CreateDirectory(work);
        return (new ToolRunContext
        {
            Project = project, Inputs = new Dictionary<string, string> { [WoSetupTool.InputNarrative] = narrative }, Host = host,
            Log = log, Writer = new SafeFileWriter(), WorkFolder = work,
        }, log);
    }

    internal sealed class Scope : IRunScope
    {
        public string RunId => "test";
        public List<string> Entries { get; } = [];
        public void Input(string path) { }
        public void Output(WriteResult result) => Entries.Add("out " + result.TargetPath);
        public void Gate(string gate, string decision) => Entries.Add($"gate {gate}={decision}");
        public void Warning(string message) => Entries.Add("warn " + message);
        public void Usage(string model, long inputTokens, long outputTokens, decimal costUsd) => Entries.Add($"usage {model} {inputTokens}/{outputTokens}");
        public void Complete() { }
        public void Fail(Exception ex) { }
        public void Dispose() { }
    }

    /// <summary>A host with the WO panel: <paramref name="assign"/> plays the user.</summary>
    internal sealed class PanelHost(Func<WoSetupSession, Task<WoAssignment?>> assign, Func<Question, string>? answer = null) : IToolHost, IWoSetupHost
    {
        public WoSetupSession? Session { get; private set; }
        public List<Question> Questions { get; } = [];
        public void Progress(string message, double? fraction = null) { }
        public Task<string> AskAsync(Question question, CancellationToken ct = default)
        {
            Questions.Add(question);
            return Task.FromResult(answer?.Invoke(question) ?? question.Options[0]);
        }
        public Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct = default) =>
            Task.FromResult(new ReviewResult(true, tables));
        public Task<bool> ConfirmAsync(string message, CancellationToken ct = default) => Task.FromResult(true);
        public Task<WoAssignment?> AssignWorkOrdersAsync(WoSetupSession session, CancellationToken ct = default)
        {
            Session = session;
            return assign(session);
        }
    }

    internal sealed class FakeClaude(Func<ClaudeRequest, string> answer) : IClaudeClient
    {
        public List<ClaudeRequest> Requests { get; } = [];
        public Task<ClaudeResult> AskAsync(ClaudeRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(new ClaudeResult(answer(request), new ClaudeUsage("fake", 1, 1, 0m)));
        }
    }
}
