namespace Toolbox.Documents.Pdf;

/// <summary>Standard Helvetica (base-14) advance widths, for wrapping text in appearance streams.</summary>
internal static class Helvetica
{
    // Widths for WinAnsi 32..126, in 1/1000 em (Adobe AFM).
    private static readonly short[] Ascii =
    [
        278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278, // 32-47
        556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 278, 278, 584, 584, 584, 556, // 48-63
        1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778, // 64-79
        667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556, // 80-95
        333, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833, 556, 556, // 96-111
        556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584,      // 112-126
    ];

    public const double Ascent = 0.718, Descent = 0.207;

    public static double Width(string s, double size)
    {
        double w = 0;
        foreach (var c in s) w += c is >= ' ' and <= '~' ? Ascii[c - 32] : 556;
        return w * size / 1000.0;
    }

    /// <summary>Greedy word wrap; explicit newlines are kept; over-long words are broken.</summary>
    public static List<string> Wrap(string text, double size, double maxWidth)
    {
        var lines = new List<string>();
        foreach (var para in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            var words = para.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var cur = "";
            foreach (var w0 in words)
            {
                var w = w0;
                while (Width(w, size) > maxWidth && w.Length > 1)
                {
                    if (cur.Length > 0) { lines.Add(cur); cur = ""; }
                    int n = w.Length - 1;
                    while (n > 1 && Width(w[..n], size) > maxWidth) n--;
                    lines.Add(w[..n]);
                    w = w[n..];
                }
                var trial = cur.Length == 0 ? w : cur + " " + w;
                if (Width(trial, size) <= maxWidth || cur.Length == 0) cur = trial;
                else { lines.Add(cur); cur = w; }
            }
            lines.Add(cur);
        }
        return lines;
    }
}
