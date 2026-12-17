using System.Text.RegularExpressions;

namespace Toolbox.Tools.WoPackages;

/// <summary>
/// A sheet number reduced to a form that matches however it was written:
///   "A726" = "A7.26" = "A-726" = "a 726"           -> A726
///   "A10.00" = "A1000"                                -> A1000   (dot inside a 1-2 digit group is a separator)
///   "A726.1", "S100.1"                                -> A726.1  (dot after 3+ digits is a sub-sheet; Base = A726)
///   "A811A", "A100B"                                  -> A811A   (suffix letter; Base = A811)
///   "AQ-001"                                          -> AQ001
/// Discipline prefixes are kept apart: "AS105" never matches "A105".
/// </summary>
public sealed partial record SheetKey(string Prefix, string Number, string Suffix, string? Sub)
{
    [GeneratedRegex(@"^(?<p>[A-Z]{1,3})[\s\-.]*(?<d1>\d{1,4})(?:[.\-](?<d2>\d{1,3}))?(?<s>[A-Z]{0,2})(?:[.\-](?<sub>\d{1,3}))?$")]
    private static partial Regex Rx();

    /// <summary>Canonical text, e.g. "A726", "A811A", "A726.1".</summary>
    public string Canonical => Prefix + Number + Suffix + (Sub is null ? "" : "." + Sub);

    /// <summary>Prefix and number only ("A811A" -> "A811", "A726.1" -> "A726").</summary>
    public string Base => Prefix + Number;

    public bool IsPlain => Suffix.Length == 0 && Sub is null;

    public override string ToString() => Canonical;

    public static SheetKey? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim().ToUpperInvariant().TrimEnd('.', ',', ';', ':');
        var m = Rx().Match(t);
        if (!m.Success) return null;
        string d1 = m.Groups["d1"].Value, d2 = m.Groups["d2"].Value, sub = m.Groups["sub"].Value;
        string number;
        string? subPart = sub.Length > 0 ? sub : null;
        if (d2.Length > 0)
        {
            if (d1.Length <= 2)
            {
                number = d1 + d2;                 // A7.26 -> A726, A10.00 -> A1000
            }
            else
            {
                if (subPart is not null) return null; // A726.1.2: not a sheet number
                number = d1;                      // A726.1 -> A726 + sub 1
                subPart = d2;
            }
        }
        else number = d1;
        if (number.Length > 5) return null;
        return new SheetKey(m.Groups["p"].Value, number, m.Groups["s"].Value, subPart);
    }

    /// <summary>Canonical form, or the trimmed upper-case text when it is not a sheet number.</summary>
    public static string Normalize(string? text) => Parse(text)?.Canonical ?? (text ?? "").Trim().ToUpperInvariant();
}
