using System.Xml;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;

namespace Toolbox.Tools.WoSetup;

/// <summary>
/// The narrative workbook as an OPC package. The SDK is used only to find parts; every part is read and written as
/// raw XML, so parts that are not edited keep their exact bytes (logos, drawings, comments, styles, other sheets).
/// </summary>
internal sealed class WoWorkbook : IDisposable
{
    public const string NarrativeSheet = "Workbook Narrative";
    public const string BuilderSheet = "Drafting WO Builder";
    public const string WorkOrdersSheet = "WorkOrders";
    public const string JobDetailsSheet = "JobDetails";

    private static readonly XNamespace RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private readonly Stream _stream;
    private readonly SpreadsheetDocument _doc;
    private readonly Dictionary<string, (string Name, WorksheetPart Part)> _sheets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SheetXml> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, uint> _sheetIds = new(StringComparer.OrdinalIgnoreCase);
    private XDocument? _workbookXml;
    private bool _workbookDirty;

    private WoWorkbook(Stream stream, bool editable)
    {
        _stream = stream;
        _doc = SpreadsheetDocument.Open(stream, editable, new OpenSettings { AutoSave = false });
        Editable = editable;
        var wb = WorkbookXml;
        foreach (var s in wb.Root!.Element(SheetXml.Ns + "sheets")?.Elements(SheetXml.Ns + "sheet") ?? [])
        {
            var name = (string?)s.Attribute("name") ?? "";
            var id = (string?)s.Attribute(RelNs + "id");
            if (id is null) continue;
            if (_doc.WorkbookPart!.GetPartById(id) is WorksheetPart wp) _sheets[name] = (name, wp);
            if (uint.TryParse((string?)s.Attribute("sheetId"), out var sid)) _sheetIds[name] = sid;
        }
        SharedStrings = ReadSharedStrings();
    }

    public bool Editable { get; }
    public IReadOnlyList<string> SharedStrings { get; }
    public IReadOnlyCollection<string> SheetNames => _sheets.Keys;

    /// <summary>Opens a workbook for reading without disturbing an open Excel session.</summary>
    public static WoWorkbook OpenRead(string path) =>
        new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), false);

    /// <summary>Opens a work-folder copy for editing.</summary>
    public static WoWorkbook OpenEdit(string path) =>
        new(new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None), true);

    private XDocument WorkbookXml => _workbookXml ??= Load(_doc.WorkbookPart!);

    public bool HasSheet(string name) => _sheets.ContainsKey(name);

    public string? ActualName(string name) => _sheets.TryGetValue(name, out var s) ? s.Name : null;

    public uint SheetId(string name) => _sheetIds.TryGetValue(name, out var id) ? id : 0;

    public SheetXml Sheet(string name, Func<int, string, string, bool>? forbidden = null, Action<CellAccess>? audit = null)
    {
        if (_loaded.TryGetValue(name, out var s)) return s;
        if (!_sheets.TryGetValue(name, out var entry)) throw new KeyNotFoundException($"The workbook has no '{name}' sheet.");
        s = new SheetXml(entry.Name, Load(entry.Part), SharedStrings, forbidden, audit);
        _loaded[name] = s;
        return s;
    }

    public IEnumerable<TableDefinitionPart> Tables(string sheet) =>
        _sheets.TryGetValue(sheet, out var e) ? e.Part.TableDefinitionParts : [];

    public static XDocument Load(OpenXmlPart part)
    {
        using var s = part.GetStream(FileMode.Open, FileAccess.Read);
        return XDocument.Load(s, LoadOptions.PreserveWhitespace);
    }

    public static void Save(OpenXmlPart part, XDocument doc)
    {
        using var s = part.GetStream(FileMode.Create, FileAccess.Write); // safe-write-ok: a package part of the work-folder copy
        using var w = XmlWriter.Create(s, new XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false), Indent = false });
        doc.Save(w);
    }

    private List<string> ReadSharedStrings()
    {
        var part = _doc.WorkbookPart!.SharedStringTablePart;
        if (part is null) return [];
        var x = Load(part);
        return x.Root!.Elements(SheetXml.Ns + "si")
            .Select(si => string.Concat(si.Descendants(SheetXml.Ns + "t").Where(t => t.Parent?.Name.LocalName != "rPh").Select(t => t.Value)))
            .ToList();
    }

    /// <summary>Saves an edited sheet part.</summary>
    public void SaveSheet(string name)
    {
        if (!Editable) throw new InvalidOperationException("Opened read-only.");
        Save(_sheets[name].Part, _loaded[name].Doc);
    }

    /// <summary>Asks Excel to recalculate every formula when the file is opened (fullCalcOnLoad).</summary>
    public void SetFullCalcOnLoad()
    {
        var root = WorkbookXml.Root!;
        var calc = root.Element(SheetXml.Ns + "calcPr");
        if (calc is null)
        {
            calc = new XElement(SheetXml.Ns + "calcPr");
            // calcPr comes after sheets/functionGroups/externalReferences/definedNames.
            var after = root.Elements().LastOrDefault(e => e.Name.LocalName is "sheets" or "functionGroups" or "externalReferences" or "definedNames");
            if (after is not null) after.AddAfterSelf(calc); else root.Add(calc);
        }
        calc.SetAttributeValue("fullCalcOnLoad", "1");
        _workbookDirty = true;
    }

    /// <summary>
    /// Drops calculation chain entries for cells whose formula was replaced or removed (Excel rebuilds the chain on
    /// the full recalculation). Returns how many entries were dropped.
    /// </summary>
    public int PruneCalcChain(IReadOnlyDictionary<uint, HashSet<string>> touchedBySheetId)
    {
        var part = _doc.WorkbookPart!.CalculationChainPart;
        if (part is null || touchedBySheetId.Count == 0) return 0;
        var x = Load(part);
        // An entry without "i" belongs to the sheet of the entry before it: work out every entry's sheet first.
        uint current = 0;
        var entries = new List<(XElement El, uint Sheet, bool Drop)>();
        foreach (var c in x.Root!.Elements(SheetXml.Ns + "c"))
        {
            if (uint.TryParse((string?)c.Attribute("i"), out var id)) current = id;
            var r = (string?)c.Attribute("r") ?? "";
            entries.Add((c, current, touchedBySheetId.TryGetValue(current, out var set) && set.Contains(r)));
        }
        int dropped = entries.Count(e => e.Drop);
        if (dropped == 0 || dropped == entries.Count) return 0; // never leave an empty chain
        uint prev = 0;
        foreach (var (el, sheet, drop) in entries)
        {
            if (drop) { el.Remove(); continue; }
            if (sheet != prev && el.Attribute("i") is null) el.SetAttributeValue("i", sheet);
            prev = sheet;
        }
        Save(part, x);
        return dropped;
    }

    public void Commit()
    {
        if (!Editable) return;
        if (_workbookDirty) Save(_doc.WorkbookPart!, WorkbookXml);
    }

    public void Dispose()
    {
        _doc.Dispose();
        _stream.Dispose();
    }
}
