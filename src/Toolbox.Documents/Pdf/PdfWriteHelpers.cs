using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;

namespace Toolbox.Documents.Pdf;

/// <summary>Low-level helpers shared by the markup and link writers (PDFsharp 6.2.x object model).</summary>
internal static class PdfWriteHelpers
{
    public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string F(double v) => Math.Round(v, 3).ToString("0.###", Inv);

    public static (double R, double G, double B) ParseColor(string? hex, (double, double, double) fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        var h = hex.Trim().TrimStart('#');
        if (h.Length == 3) h = string.Concat(h.Select(c => new string(c, 2)));
        if (h.Length != 6 || !int.TryParse(h, NumberStyles.HexNumber, Inv, out var v)) return fallback;
        return (((v >> 16) & 255) / 255.0, ((v >> 8) & 255) / 255.0, (v & 255) / 255.0);
    }

    public static string ColorHex((double R, double G, double B) c) =>
        $"#{(int)Math.Round(c.R * 255):X2}{(int)Math.Round(c.G * 255):X2}{(int)Math.Round(c.B * 255):X2}";

    public static string Rgb((double R, double G, double B) c) => $"{F(c.R)} {F(c.G)} {F(c.B)}";

    public static PdfArray ColorArray(PdfDocument doc, (double R, double G, double B) c) =>
        new(doc, new PdfReal(Math.Round(c.R, 4)), new PdfReal(Math.Round(c.G, 4)), new PdfReal(Math.Round(c.B, 4)));

    public static PdfArray Numbers(PdfDocument doc, params double[] v) =>
        new(doc, v.Select(x => (PdfItem)new PdfReal(Math.Round(x, 3))).ToArray());

    public static PdfArray RectArray(PdfDocument doc, UserRect r) => Numbers(doc, r.Left, r.Bottom, r.Right, r.Top);

    /// <summary>PDF date string, e.g. D:20261217104500-07'00'.</summary>
    public static string PdfDate(DateTimeOffset t)
    {
        var o = t.Offset;
        var sign = o < TimeSpan.Zero ? '-' : '+';
        o = o.Duration();
        return $"D:{t:yyyyMMddHHmmss}{sign}{o.Hours:00}'{o.Minutes:00}'";
    }

    /// <summary>16 uppercase letters, the same shape Bluebeam uses for /NM.</summary>
    public static string NewName()
    {
        Span<byte> b = stackalloc byte[16];
        RandomNumberGenerator.Fill(b);
        var sb = new StringBuilder(16);
        foreach (var x in b) sb.Append((char)('A' + x % 26));
        return sb.ToString();
    }

    /// <summary>A text string object: PDFDocEncoding when plain ASCII, else UTF-16BE.</summary>
    public static PdfString Text(string s) =>
        s.All(c => c < 128) ? new PdfString(s) : new PdfString(s, PdfStringEncoding.Unicode);

    /// <summary>Escapes a WinAnsi string literal for a content stream.</summary>
    public static string ContentString(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        sb.Append('(');
        foreach (var c in s)
        {
            char ch = c <= 255 ? c : '?';
            if (ch is '(' or ')' or '\\') sb.Append('\\').Append(ch);
            else if (ch < 32) sb.Append(' ');
            else if (ch > 126) sb.Append('\\').Append(Convert.ToString(ch, 8).PadLeft(3, '0'));
            else sb.Append(ch);
        }
        return sb.Append(')').ToString();
    }

    public static string XmlEscape(string s) => s
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    public static PageFrame Frame(PdfPage page)
    {
        var box = BoxOf(page, "/CropBox") ?? BoxOf(page, "/MediaBox") ?? new UserRect(0, 0, 612, 792);
        var media = BoxOf(page, "/MediaBox");
        if (media is { } m)
        {
            // The visible area is the CropBox clipped to the MediaBox.
            box = new UserRect(Math.Max(box.Left, m.Left), Math.Max(box.Bottom, m.Bottom), Math.Min(box.Right, m.Right), Math.Min(box.Top, m.Top));
        }
        int rot = page.Elements.ContainsKey("/Rotate") ? page.Elements.GetInteger("/Rotate") : 0;
        return PageFrame.Create(box.Left, box.Bottom, box.Right, box.Top, rot);
    }

    private static UserRect? BoxOf(PdfPage page, string key)
    {
        // PDFsharp keeps page boxes as PdfRectangle (not PdfArray) once parsed; GetRectangle handles both
        // and resolves references. Inherited boxes are copied onto the page by PDFsharp when it opens the file.
        if (!page.Elements.ContainsKey(key)) return null;
        var r = page.Elements.GetRectangle(key);
        if (r.IsZero) return null;
        return new UserRect(Math.Min(r.X1, r.X2), Math.Min(r.Y1, r.Y2), Math.Max(r.X1, r.X2), Math.Max(r.Y1, r.Y2));
    }

    /// <summary>Returns the page's /Annots array (creating it, or resolving an indirect one).</summary>
    public static PdfArray Annots(PdfDocument doc, PdfPage page)
    {
        var item = page.Elements["/Annots"];
        if (item is PdfReference r && r.Value is PdfArray ra) return ra;
        if (item is PdfArray a) return a;
        var na = new PdfArray(doc);
        page.Elements["/Annots"] = na;
        return na;
    }

    /// <summary>Adds an annotation dictionary as an indirect object and appends it to the page.</summary>
    public static void AddAnnot(PdfDocument doc, PdfPage page, PdfDictionary annot)
    {
        annot.Elements["/P"] = page.Reference ?? (PdfItem)PdfNull.Value;
        doc.Internals.AddObject(annot);
        Annots(doc, page).Elements.Add(annot.Reference!);
    }

    /// <summary>
    /// Creates a normal appearance stream (/AP /N) in the same shape Bluebeam writes:
    /// BBox = Rect in user space, Matrix translating the BBox to the origin, content in user space.
    /// </summary>
    public static PdfDictionary Appearance(PdfDocument doc, UserRect rect, string content, PdfDictionary? resources = null)
    {
        var form = new PdfDictionary(doc);
        form.Elements.SetName("/Type", "/XObject");
        form.Elements.SetName("/Subtype", "/Form");
        form.Elements.SetInteger("/FormType", 1);
        form.Elements["/BBox"] = RectArray(doc, rect);
        form.Elements["/Matrix"] = Numbers(doc, 1, 0, 0, 1, -rect.Left, -rect.Bottom);
        resources ??= new PdfDictionary(doc);
        if (!resources.Elements.ContainsKey("/ProcSet"))
            resources.Elements["/ProcSet"] = new PdfArray(doc, new PdfName("/PDF"), new PdfName("/Text"));
        form.Elements["/Resources"] = resources;
        form.CreateStream(Encoding.Latin1.GetBytes(content));
        doc.Internals.AddObject(form);
        var ap = new PdfDictionary(doc);
        ap.Elements["/N"] = form.Reference!;
        return ap;
    }

    public static PdfDictionary HelveticaFont(PdfDocument doc)
    {
        var font = new PdfDictionary(doc);
        font.Elements.SetName("/Type", "/Font");
        font.Elements.SetName("/Subtype", "/Type1");
        font.Elements.SetName("/BaseFont", "/Helvetica");
        font.Elements.SetName("/Encoding", "/WinAnsiEncoding");
        doc.Internals.AddObject(font);
        return font;
    }

    public static PdfDictionary FontResources(PdfDocument doc, PdfDictionary helv)
    {
        var res = new PdfDictionary(doc);
        var fonts = new PdfDictionary(doc);
        fonts.Elements["/Helv"] = helv.Reference!;
        res.Elements["/Font"] = fonts;
        res.Elements["/ProcSet"] = new PdfArray(doc, new PdfName("/PDF"), new PdfName("/Text"));
        return res;
    }

    public static PdfDictionary AlphaResources(PdfDocument doc, double alpha, bool multiply)
    {
        var res = new PdfDictionary(doc);
        var gs = new PdfDictionary(doc);
        gs.Elements.SetName("/Type", "/ExtGState");
        gs.Elements["/CA"] = new PdfReal(alpha);
        gs.Elements["/ca"] = new PdfReal(alpha);
        if (multiply) gs.Elements.SetName("/BM", "/Multiply");
        var gss = new PdfDictionary(doc);
        gss.Elements["/GS0"] = gs;
        res.Elements["/ExtGState"] = gss;
        res.Elements["/ProcSet"] = new PdfArray(doc, new PdfName("/PDF"));
        return res;
    }

    /// <summary>Opens a PDF for modification without locking out readers.</summary>
    public static PdfDocument OpenModify(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return PdfSharp.Pdf.IO.PdfReader.Open(fs, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Modify);
    }

    public static PdfDocument OpenImport(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return PdfSharp.Pdf.IO.PdfReader.Open(fs, PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
    }

    /// <summary>
    /// Runs a PDFsharp operation. Some PDFs (e.g. object-stream files where one stream references an object
    /// in another) make PDFsharp 6.2.4 throw "The given key 'N 0' was not present" while copying pages, although
    /// Revu and Acrobat read them fine. When that happens, the source file the operation was working on is
    /// re-saved by PdfPig into a plain PDF in a temp folder and the whole operation is retried with it.
    /// <paramref name="body"/> must ask <c>map(path)</c> for the path to open, for every source it opens.
    /// The original files are only read; the plain copies are temp files removed afterwards.
    /// </summary>
    public static void WithReadableSources(Action<Func<string, string>> body)
    {
        var plain = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                string? last = null;
                string Map(string path)
                {
                    var full = System.IO.Path.GetFullPath(path);
                    last = full;
                    return plain.TryGetValue(full, out var p) ? p : full;
                }
                try { body(Map); return; }
                catch (Exception e) when (IsPdfSharpReadBug(e) && last is not null && !plain.ContainsKey(last) && attempt < 8)
                {
                    plain[last] = PlainCopy(last);
                }
            }
        }
        finally
        {
            foreach (var p in plain.Values)
                try { File.Delete(p); } catch (IOException) { } catch (UnauthorizedAccessException) { } // safe-write-ok: our own temp copy in %TEMP%\toolbox-pdf
        }
    }

    internal static bool IsPdfSharpReadBug(Exception e)
    {
        for (var x = e; x is not null; x = x.InnerException)
            if (x is KeyNotFoundException || x is PdfSharp.Pdf.IO.PdfReaderException) return true;
        return false;
    }

    /// <summary>Re-saves a PDF with PdfPig (no object streams) into %TEMP%\toolbox-pdf; returns the new path.</summary>
    internal static string PlainCopy(string path)
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "toolbox-pdf");
        Directory.CreateDirectory(dir);
        var dest = System.IO.Path.Combine(dir, $"{Guid.NewGuid():N}.pdf");
        using (var fs = new FileStream(dest, FileMode.CreateNew, FileAccess.Write)) // safe-write-ok: new temp file in %TEMP%\toolbox-pdf
        {
            var bytes = UglyToad.PdfPig.Writer.PdfMerger.Merge(path);
            fs.Write(bytes, 0, bytes.Length);
        }
        return dest;
    }

    public static void EnsureDestFolder(string dest)
    {
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(dest));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    public static void CheckNotSame(string source, string dest)
    {
        if (string.Equals(System.IO.Path.GetFullPath(source), System.IO.Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Destination must differ from the source; the source is never changed.", nameof(dest));
    }
}
