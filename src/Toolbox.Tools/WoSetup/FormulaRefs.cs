using System.Text;
using System.Text.RegularExpressions;

namespace Toolbox.Tools.WoSetup;

/// <summary>A1 cell reference helpers.</summary>
public static partial class A1
{
    public const int MaxCol = 16384;
    public const int MaxRow = 1048576;

    public static int ColIndex(string col) => col.ToUpperInvariant().Aggregate(0, (n, ch) => n * 26 + (ch - 'A' + 1));

    public static string ColName(int index)
    {
        var sb = new StringBuilder();
        for (int n = index; n > 0; n = (n - 1) / 26) sb.Insert(0, (char)('A' + (n - 1) % 26));
        return sb.ToString();
    }

    public static (string Col, int Row) Split(string cellRef)
    {
        var m = RefRx().Match(cellRef ?? "");
        return m.Success ? (m.Groups[1].Value.ToUpperInvariant(), int.Parse(m.Groups[2].Value)) : ("", 0);
    }

    public static string Ref(string col, int row) => col + row;

    [GeneratedRegex(@"^\$?([A-Za-z]{1,3})\$?([0-9]+)$")]
    private static partial Regex RefRx();
}

/// <summary>One A1 cell reference inside a formula.</summary>
/// <param name="Sheet">The sheet it is qualified with (unquoted name), or null for the formula's own sheet.</param>
public readonly record struct CellRefToken(string? Sheet, int Col, bool ColAbs, int Row, bool RowAbs)
{
    public CellRefToken Shift(int dRow, int dCol) =>
        this with { Row = RowAbs ? Row : Row + dRow, Col = ColAbs ? Col : Col + dCol };

    public bool IsValid => Col is >= 1 and <= A1.MaxCol && Row is >= 1 and <= A1.MaxRow;

    public override string ToString() => (ColAbs ? "$" : "") + A1.ColName(Col) + (RowAbs ? "$" : "") + Row;
}

/// <summary>
/// Reads and rewrites the A1 references of an Excel formula (the text of an &lt;f&gt; element), so a row's formula
/// can be copied to another row the way Excel's R1C1 copy does. String literals, quoted sheet names, function names
/// and error literals are left alone; whole-column/row references (A:A, 1:1) are not cell references and stay as they are.
/// </summary>
public static partial class FormulaRefs
{
    public static bool HasRefError(string? formula) => formula?.Contains("#REF!", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Every cell reference, in order.</summary>
    public static IReadOnlyList<CellRefToken> Refs(string formula)
    {
        var list = new List<CellRefToken>();
        Rewrite(formula, t => { list.Add(t); return t; });
        return list;
    }

    /// <summary>Excel's copy rule: relative parts move by the offset, absolute ($) parts stay.</summary>
    public static string Shift(string formula, int dRow, int dCol = 0) => Rewrite(formula, t => t.Shift(dRow, dCol));

    /// <summary>Rewrites every cell reference with <paramref name="map"/>. A reference moved off the sheet becomes #REF!.</summary>
    public static string Rewrite(string formula, Func<CellRefToken, CellRefToken> map)
    {
        ArgumentNullException.ThrowIfNull(formula);
        var sb = new StringBuilder(formula.Length + 8);
        string? pendingSheet = null;   // "Sheet!" just written
        string? rangeSheet = null;     // sheet of the reference just before a ':'
        string? lastRefSheet = null;
        bool lastWasRef = false;
        int i = 0;
        while (i < formula.Length)
        {
            char c = formula[i];
            if (c == '"')
            {
                int j = i + 1;
                while (j < formula.Length)
                {
                    if (formula[j] == '"') { if (j + 1 < formula.Length && formula[j + 1] == '"') { j += 2; continue; } break; }
                    j++;
                }
                j = Math.Min(j + 1, formula.Length);
                sb.Append(formula, i, j - i);
                i = j; lastWasRef = false; pendingSheet = null; rangeSheet = null;
                continue;
            }
            if (c == '\'')
            {
                int j = i + 1;
                var name = new StringBuilder();
                while (j < formula.Length)
                {
                    if (formula[j] == '\'') { if (j + 1 < formula.Length && formula[j + 1] == '\'') { name.Append('\''); j += 2; continue; } break; }
                    name.Append(formula[j]); j++;
                }
                j = Math.Min(j + 1, formula.Length);
                sb.Append(formula, i, j - i);
                i = j;
                if (i < formula.Length && formula[i] == '!') { sb.Append('!'); i++; pendingSheet = name.ToString(); }
                lastWasRef = false; rangeSheet = null;
                continue;
            }
            if (c == '#')
            {
                var em = ErrorRx().Match(formula, i);
                if (em.Success && em.Index == i)
                {
                    sb.Append(em.Value); i += em.Length; lastWasRef = false; pendingSheet = null; rangeSheet = null;
                    continue;
                }
            }
            bool boundary = i == 0 || !IsIdentChar(formula[i - 1]);
            if (boundary && (char.IsLetter(c) || c == '$' || c == '_'))
            {
                var sm = SheetRx().Match(formula, i);
                if (sm.Success && sm.Index == i)
                {
                    sb.Append(sm.Value);
                    pendingSheet = sm.Groups[1].Value;
                    i += sm.Length; lastWasRef = false; rangeSheet = null;
                    continue;
                }
                var rm = CellRx().Match(formula, i);
                if (rm.Success && rm.Index == i)
                {
                    var tok = new CellRefToken(pendingSheet ?? rangeSheet, A1.ColIndex(rm.Groups[2].Value), rm.Groups[1].Length > 0,
                        int.TryParse(rm.Groups[4].Value, out var rr) ? rr : 0, rm.Groups[3].Length > 0);
                    if (tok.IsValid)
                    {
                        var nt = map(tok);
                        sb.Append(nt.IsValid ? nt.ToString() : "#REF!");
                        lastRefSheet = tok.Sheet;
                        i += rm.Length; lastWasRef = true; pendingSheet = null; rangeSheet = null;
                        continue;
                    }
                }
                var im = IdentRx().Match(formula, i);
                if (im.Success && im.Index == i && im.Length > 0)
                {
                    sb.Append(im.Value); i += im.Length; lastWasRef = false; pendingSheet = null; rangeSheet = null;
                    continue;
                }
            }
            if (c == ':' && lastWasRef) rangeSheet = lastRefSheet;
            else if (!char.IsWhiteSpace(c)) rangeSheet = null;
            sb.Append(c);
            i++;
            lastWasRef = false;
            if (c != '!') pendingSheet = null;
        }
        return sb.ToString();
    }

    private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '.' or '$';

    [GeneratedRegex(@"\G([A-Za-z_][A-Za-z0-9_.]*)!")]
    private static partial Regex SheetRx();

    [GeneratedRegex(@"\G(\$?)([A-Za-z]{1,3})(\$?)([0-9]{1,7})(?![A-Za-z0-9_(!.])")]
    private static partial Regex CellRx();

    [GeneratedRegex(@"\G[A-Za-z_][A-Za-z0-9_.]*")]
    private static partial Regex IdentRx();

    [GeneratedRegex(@"\G#(REF!|NAME\?|VALUE!|DIV/0!|N/A|NUM!|NULL!|SPILL!|CALC!)", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorRx();
}
