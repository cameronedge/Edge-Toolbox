// Shared contracts owned by the MANAGER. Coordinates: PDF points, origin TOP-LEFT of the page
// (y grows downward) everywhere in this API; implementations convert to PDF user space.
namespace Toolbox.Documents;

public readonly record struct RectPt(double X, double Y, double W, double H);

public sealed record PdfWord(string Text, int Page, RectPt Box);

public interface IPdfDocument : IDisposable
{
    string Path { get; }
    int PageCount { get; }
    (double Width, double Height) PageSize(int pageIndex);
    /// <summary>Renders a page (or a region of it) to PNG at the given pixel width.</summary>
    Task<byte[]> RenderPngAsync(int pageIndex, int widthPx, RectPt? region = null, CancellationToken ct = default);
    /// <summary>Text words with positions (vector text only; empty for scanned pages).</summary>
    IReadOnlyList<PdfWord> Words(int pageIndex);
    /// <summary>Sheet number found in the title block (e.g. "A7.01"), or null.</summary>
    string? SheetNumber(int pageIndex);
    /// <summary>Parses every page ahead of time (in parallel) so Words/SheetNumber calls are instant.</summary>
    Task PrefetchAsync(CancellationToken ct = default);
}

public interface IPdfService
{
    IPdfDocument Open(string path);
    /// <summary>Writes a new PDF holding the given pages (0-based) in order, to a temp path.</summary>
    Task ExtractPagesAsync(string source, IReadOnlyList<int> pages, string destTemp, CancellationToken ct = default);
    Task MergeAsync(IReadOnlyList<string> sources, string destTemp, CancellationToken ct = default);
}

public enum MarkupKind { Cloud, Callout, Arrow, Rectangle, Highlight, Text, Ink, Line }

/// <summary>A markup that must appear in Bluebeam's Markups List and stay editable.</summary>
public sealed record Markup(
    MarkupKind Kind,
    int Page,
    RectPt Box,
    string Text = "",
    string Subject = "",
    string Author = "Toolbox",
    string ColorHex = "#FF0000",
    (double X, double Y)? LeaderTo = null,
    IReadOnlyList<(double X, double Y)>? Vertices = null,
    double FontSize = 9,
    double LineWidth = 0); // points; 0 = the kind's default. Ink: Vertices is the stroke. Line: Vertices [start, end].

public interface IPdfMarkupWriter
{
    /// <summary>Copies source to destTemp adding the markups (source unchanged).</summary>
    Task WriteAsync(string source, string destTemp, IReadOnlyList<Markup> markups, CancellationToken ct = default);
}

/// <summary>A clickable highlighted box that jumps to a zoomed area, in this or another PDF.</summary>
public sealed record LinkSpec(
    int SourcePage,
    RectPt SourceBox,
    int TargetPage,
    RectPt TargetArea,
    string? TargetFile = null,      // null = same document; else path relative to the source file
    string HighlightHex = "#2F80ED",
    string? Tooltip = null,
    string HighlightStyle = "companion-square"); // "companion-square" | "link-appearance" | "border-only"

public interface IPdfLinkWriter
{
    Task WriteAsync(string source, string destTemp, IReadOnlyList<LinkSpec> links, CancellationToken ct = default);
}

public interface IOcrService
{
    /// <summary>
    /// OCR of a page image. If the image shows a region of the page, pass the region's top-left corner
    /// (points) as <paramref name="origin"/> so word boxes come back in whole-page points.
    /// </summary>
    Task<IReadOnlyList<PdfWord>> ReadAsync(byte[] png, int page, double pxPerPt, CancellationToken ct = default, (double X, double Y)? origin = null);
}

/// <summary>Excel without Excel installed. Reads only allow-listed columns.</summary>
public interface IExcelService
{
    /// <summary>Rows of the sheet, limited to the given column letters (e.g. "A".."N"). Other columns are never read.</summary>
    IReadOnlyList<IReadOnlyDictionary<string, string>> ReadRows(string path, string sheet, IReadOnlyList<string> allowedColumns, int firstRow = 1);
    IReadOnlyList<string> SheetNames(string path);
}

public sealed record CadRunResult(bool Ok, string Log, IReadOnlyList<string> Outputs);

public interface ICadRunner
{
    bool IsAvailable { get; }
    /// <summary>Runs an AutoCAD Core Console script against a drawing (or none).</summary>
    Task<CadRunResult> RunScriptAsync(string? dwg, string scriptText, string workFolder, CancellationToken ct = default);
}
