using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Toolbox.Documents.Cad;

/// <summary>Helpers for generating Core Console scripts (ported from the schedule skills).</summary>
public static partial class Lisp
{
    /// <summary>
    /// A LISP string literal. \ and " are escaped; non-ASCII becomes AutoCAD's "\U+XXXX" so the .scr stays ASCII
    /// (written as "\\U+XXXX" in LISP, which is the string \U+XXXX that AutoCAD text renders as the character).
    /// </summary>
    public static string Str(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('"');
        foreach (var ch in s)
        {
            if (ch == '\\') sb.Append(@"\\");
            else if (ch == '"') sb.Append("\\\"");
            else if (ch > 126) sb.Append(@"\\U+").Append(((int)ch).ToString("X4"));
            else if (ch < 32) sb.Append(' ');
            else sb.Append(ch);
        }
        return sb.Append('"').ToString();
    }

    public static string Num(double d) => Math.Round(d, 6).ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>Collapses a multi-line LISP block to one line (script lines are fed to the command line).</summary>
    public static string OneLine(string block) => WhitespaceRun().Replace(block.Trim(), " ");

    [GeneratedRegex(@"\r?\n\s*")]
    private static partial Regex WhitespaceRun();

    /// <summary>Natural sort key: upper case, every digit run padded to 10, so HW-2 &lt; HW-10 and HW-99 &lt; HW-100.</summary>
    public static string NaturalKey(string name) =>
        Digits().Replace(name.ToUpperInvariant(), m => m.Value.PadLeft(10, '0'));

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    /// <summary>XREF (block) name from a file name: drops , ; = &lt; &gt; / \ " : ? * | ` (the file itself is not renamed).</summary>
    public static string XrefName(string fileBaseName) =>
        MultiSpace().Replace(XrefBad().Replace(fileBaseName, ""), " ").Trim();

    [GeneratedRegex(@"[,;=<>/\\"":?*|`]")]
    private static partial Regex XrefBad();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpace();

    /// <summary>
    /// Entry file name "&lt;TAG&gt; &lt;DESC&gt;" (no extension): " -> IN, / \ -> -, ; -> ",", : * ? &lt; &gt; | dropped,
    /// description cut at a word boundary near <paramref name="nameLength"/>, no dangling connector at the end.
    /// </summary>
    public static string EntryFileName(string tag, string desc, int nameLength = 60)
    {
        var d = desc.Replace("\"", "IN");
        d = Regex.Replace(d, @"[\\/]", "-");
        d = d.Replace(";", ",");
        d = Regex.Replace(d, @"[:*?<>|]", "");
        d = MultiSpace().Replace(d, " ").Trim();
        if (d.Length > nameLength)
        {
            d = d[..nameLength];
            var sp = d.LastIndexOf(' ');
            if (sp > 20) d = d[..sp];
        }
        string prev;
        do
        {
            prev = d;
            d = DanglingTail().Replace(d.TrimEnd(' ', '-', ',', '.', '('), "");
        } while (d != prev);
        var t = Regex.Replace(tag, @"[\\/:*?""<>|]", "-");
        return $"{t} {d}".Trim();
    }

    // PowerShell -replace is case-insensitive, hence IgnoreCase.
    [GeneratedRegex(@"\s+(X|W-|W|FOR|AND|TO|OF|AT|WITH|&|PLEASE)$", RegexOptions.IgnoreCase)]
    private static partial Regex DanglingTail();
}
