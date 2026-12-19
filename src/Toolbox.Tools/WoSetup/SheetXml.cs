using System.Globalization;
using System.Xml.Linq;

namespace Toolbox.Tools.WoSetup;

/// <summary>A cell the WO setup code looked at; the read audit lets tests prove what was (and wasn't) read.</summary>
public readonly record struct CellAccess(string Sheet, int Row, string Col, string Kind);

/// <summary>
/// One worksheet part as XML. Cells are read and edited in place: untouched cells, rows and every other element of the
/// sheet (drawings, validations, conditional formats, extLst) stay exactly as they were. Values are only decoded for
/// cells the caller asks for, and only as text (numbers are never decoded). Each read goes through <see cref="Guard"/>.
/// </summary>
internal sealed class SheetXml
{
    public static readonly XNamespace Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XName RowName = Ns + "row", CellName = Ns + "c", FName = Ns + "f", VName = Ns + "v", IsName = Ns + "is", TName = Ns + "t";

    private readonly IReadOnlyList<string> _sst;
    private readonly Dictionary<int, XElement> _rows = [];

    public SheetXml(string name, XDocument doc, IReadOnlyList<string> sharedStrings, Func<int, string, string, bool>? forbidden = null, Action<CellAccess>? audit = null)
    {
        Name = name;
        Doc = doc;
        _sst = sharedStrings;
        Forbidden = forbidden ?? ((_, _, _) => false);
        Audit = audit;
        SheetData = doc.Root!.Element(Ns + "sheetData") ?? throw new InvalidDataException($"Sheet '{name}' has no sheetData.");
        int last = 0;
        foreach (var r in SheetData.Elements(RowName))
        {
            int n = (int?)r.Attribute("r") ?? last + 1;
            last = n;
            _rows[n] = r;
        }
    }

    public string Name { get; }
    public XDocument Doc { get; }
    public XElement SheetData { get; }
    /// <summary>(row, column, kind) → true when that read is off limits. Kind is "text" or "formula".</summary>
    public Func<int, string, string, bool> Forbidden { get; set; }
    public Action<CellAccess>? Audit { get; }
    public HashSet<string> Touched { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Cells that held a formula before an edit and hold none after (their calc chain entries must go).</summary>
    public HashSet<string> FormulasRemoved { get; } = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<int> RowNumbers => _rows.Keys.OrderBy(k => k);
    public int LastRow => _rows.Count == 0 ? 0 : _rows.Keys.Max();

    private void Guard(int row, string col, string kind)
    {
        if (Forbidden(row, col, kind)) throw new InvalidOperationException($"WO setup tried to read {Name}!{col}{row}, which is off limits (pricing).");
        Audit?.Invoke(new CellAccess(Name, row, col, kind));
    }

    public XElement? Row(int row) => _rows.GetValueOrDefault(row);

    public XElement? Cell(int row, string col)
    {
        if (!_rows.TryGetValue(row, out var r)) return null;
        var target = col + row;
        return r.Elements(CellName).FirstOrDefault(c => string.Equals((string?)c.Attribute("r"), target, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Cells of a row as (column, element), without decoding anything.</summary>
    public IEnumerable<(string Col, XElement Cell)> Cells(int row) =>
        Row(row)?.Elements(CellName).Select(c => (A1.Split((string?)c.Attribute("r") ?? "").Col, c)).Where(x => x.Col.Length > 0) ?? [];

    /// <summary>The text of a text cell (shared, inline or formula string); null for numbers, blanks and errors.</summary>
    public string? Text(int row, string col)
    {
        Guard(row, col, "text");
        var c = Cell(row, col);
        if (c is null) return null;
        var t = (string?)c.Attribute("t");
        switch (t)
        {
            case "s":
                return int.TryParse(c.Element(VName)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) && i >= 0 && i < _sst.Count ? _sst[i] : null;
            case "inlineStr":
                return string.Concat(c.Element(IsName)?.Descendants(TName).Select(x => x.Value) ?? []);
            case "str":
                return c.Element(VName)?.Value;
            default:
                return null; // numbers, booleans, errors: never decoded
        }
    }

    /// <summary>
    /// A typed number (no formula); null for anything else. Guarded as kind "number": sheets only allow it for
    /// columns that are not pricing (the builder's Adj Eng Hours).
    /// </summary>
    public double? Number(int row, string col)
    {
        Guard(row, col, "number");
        var c = Cell(row, col);
        if (c is null || c.Element(FName) is not null || (string?)c.Attribute("t") is not (null or "n")) return null;
        return double.TryParse(c.Element(VName)?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    /// <summary>The formula text (without '='), expanding a shared formula child from its master; null when none.</summary>
    public string? Formula(int row, string col)
    {
        Guard(row, col, "formula");
        var c = Cell(row, col);
        var f = c?.Element(FName);
        if (f is null) return null;
        if ((string?)f.Attribute("t") == "shared" && f.Value.Length == 0)
        {
            var master = SharedMaster((string?)f.Attribute("si"));
            if (master is null) return null;
            var (mc, mr) = A1.Split((string?)master.Parent!.Attribute("r") ?? "");
            return FormulaRefs.Shift(master.Value, row - mr, A1.ColIndex(col) - A1.ColIndex(mc));
        }
        return (string?)f.Attribute("t") is null or "shared" ? f.Value : null;
    }

    public bool HasContent(int row, string col)
    {
        var c = Cell(row, col);
        return c is not null && (c.Element(VName) is not null || c.Element(FName) is not null || c.Element(IsName) is not null);
    }

    private XElement? SharedMaster(string? si) =>
        si is null ? null : SheetData.Descendants(FName).FirstOrDefault(f => (string?)f.Attribute("t") == "shared" && (string?)f.Attribute("si") == si && f.Attribute("ref") is not null);

    // ------------------------------------------------------------------ editing

    /// <summary>
    /// Turns every shared-formula group that has a member in <paramref name="cells"/> into ordinary formulas, so a
    /// member can be overwritten without breaking the others. Cached values are kept.
    /// </summary>
    public int UnshareGroupsTouching(IEnumerable<string> cells)
    {
        var want = new HashSet<string>(cells, StringComparer.OrdinalIgnoreCase);
        var groups = SheetData.Descendants(FName).Where(f => (string?)f.Attribute("t") == "shared" && f.Attribute("si") is not null)
            .GroupBy(f => (string)f.Attribute("si")!).ToList();
        int n = 0;
        foreach (var g in groups)
        {
            if (!g.Any(f => want.Contains((string?)f.Parent!.Attribute("r") ?? ""))) continue;
            var master = g.FirstOrDefault(f => f.Attribute("ref") is not null && f.Value.Length > 0);
            if (master is null) continue;
            var (mc, mr) = A1.Split((string?)master.Parent!.Attribute("r") ?? "");
            var text = master.Value;
            foreach (var f in g)
            {
                var (cc, cr) = A1.Split((string?)f.Parent!.Attribute("r") ?? "");
                var formula = f == master ? text : FormulaRefs.Shift(text, cr - mr, A1.ColIndex(cc) - A1.ColIndex(mc));
                f.ReplaceWith(new XElement(FName, formula));
                n++;
            }
        }
        return n;
    }

    public XElement GetOrCreateRow(int row, XElement? styleFrom = null)
    {
        if (_rows.TryGetValue(row, out var r)) return r;
        r = new XElement(RowName, new XAttribute("r", row));
        if (styleFrom is not null)
            foreach (var a in styleFrom.Attributes().Where(a => a.Name.LocalName is "s" or "customFormat" or "ht" or "customHeight" && a.Name.NamespaceName.Length == 0))
                r.SetAttributeValue(a.Name, a.Value);
        var after = _rows.Keys.Where(k => k < row).DefaultIfEmpty(0).Max();
        if (after > 0) _rows[after].AddAfterSelf(r);
        else SheetData.AddFirst(r);
        _rows[row] = r;
        return r;
    }

    public XElement GetOrCreateCell(int row, string col, string? style = null)
    {
        var existing = Cell(row, col);
        if (existing is not null) return existing;
        var r = GetOrCreateRow(row);
        var c = new XElement(CellName, new XAttribute("r", col + row));
        if (style is not null) c.SetAttributeValue("s", style);
        int idx = A1.ColIndex(col);
        var before = r.Elements(CellName).FirstOrDefault(x => A1.ColIndex(A1.Split((string?)x.Attribute("r") ?? "").Col) > idx);
        if (before is not null) before.AddBeforeSelf(c); else r.Add(c);
        FixSpans(r, idx);
        return c;
    }

    private static void FixSpans(XElement row, int col)
    {
        var spans = (string?)row.Attribute("spans");
        if (spans is null) return;
        var parts = spans.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var lo) || !int.TryParse(parts[1], out var hi)) { row.Attribute("spans")!.Remove(); return; }
        if (col < lo || col > hi) row.SetAttributeValue("spans", $"{Math.Min(lo, col)}:{Math.Max(hi, col)}");
    }

    private void Strip(XElement c, bool keepsFormula = false)
    {
        if (!keepsFormula && c.Element(FName) is not null) FormulasRemoved.Add((string?)c.Attribute("r") ?? "");
        if (keepsFormula) FormulasRemoved.Remove((string?)c.Attribute("r") ?? "");
        c.Elements().Where(e => e.Name == FName || e.Name == VName || e.Name == IsName).Remove();
        c.Attribute("t")?.Remove();
    }

    public void SetText(int row, string col, string text, string? style = null)
    {
        var c = GetOrCreateCell(row, col, style);
        Strip(c);
        c.SetAttributeValue("t", "inlineStr");
        var t = new XElement(TName, text);
        if (text.Length > 0 && (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1])))
            t.SetAttributeValue(XNamespace.Xml + "space", "preserve");
        AddInOrder(c, new XElement(IsName, t));
        Touched.Add(col + row);
    }

    /// <summary>Writes a formula with no cached value (the workbook recalculates on open).</summary>
    public void SetFormula(int row, string col, string formula, string? style = null)
    {
        var c = GetOrCreateCell(row, col, style);
        Strip(c, keepsFormula: true);
        AddInOrder(c, new XElement(FName, formula.StartsWith('=') ? formula[1..] : formula));
        Touched.Add(col + row);
    }

    public void SetNumber(int row, string col, double value, string? style = null)
    {
        var c = GetOrCreateCell(row, col, style);
        Strip(c);
        AddInOrder(c, new XElement(VName, value.ToString("R", CultureInfo.InvariantCulture)));
        Touched.Add(col + row);
    }

    /// <summary>Removes the value/formula of a cell, keeping its style.</summary>
    public void Clear(int row, string col)
    {
        var c = Cell(row, col);
        if (c is null) return;
        if (c.Element(FName) is null && c.Element(VName) is null && c.Element(IsName) is null) return;
        Strip(c);
        Touched.Add(col + row);
    }

    /// <summary>Puts a copy of a cell element (opaque, nothing decoded) at another address, replacing what was there.</summary>
    public void PutCopy(int row, string col, XElement source)
    {
        var copy = new XElement(source);
        copy.SetAttributeValue("r", col + row);
        var existing = Cell(row, col);
        if (existing?.Element(FName) is not null && copy.Element(FName) is null) FormulasRemoved.Add(col + row);
        if (existing is not null) existing.ReplaceWith(copy);
        else
        {
            var placeholder = GetOrCreateCell(row, col);
            placeholder.ReplaceWith(copy);
        }
        Touched.Add(col + row);
    }

    private static void AddInOrder(XElement c, XElement child)
    {
        // Schema order inside <c>: f, v, is, extLst.
        var ext = c.Elements().FirstOrDefault(e => e.Name.LocalName == "extLst");
        if (ext is not null) ext.AddBeforeSelf(child); else c.Add(child);
    }

    public string? StyleOf(int row, string col) => (string?)Cell(row, col)?.Attribute("s");

    /// <summary>Grows the &lt;dimension&gt; to cover a row/column.</summary>
    public void Cover(int row, string col)
    {
        var dim = Doc.Root!.Element(Ns + "dimension");
        var refAttr = (string?)dim?.Attribute("ref");
        if (refAttr is null) return;
        var parts = refAttr.Split(':');
        var (c1, r1) = A1.Split(parts[0]);
        var (c2, r2) = parts.Length > 1 ? A1.Split(parts[1]) : (c1, r1);
        if (c1.Length == 0 || c2.Length == 0) return;
        int nr2 = Math.Max(r2, row), nc2 = Math.Max(A1.ColIndex(c2), A1.ColIndex(col));
        int nr1 = Math.Min(r1, row), nc1 = Math.Min(A1.ColIndex(c1), A1.ColIndex(col));
        var next = $"{A1.ColName(nc1)}{nr1}:{A1.ColName(nc2)}{nr2}";
        if (next != refAttr) dim!.SetAttributeValue("ref", next);
    }
}
