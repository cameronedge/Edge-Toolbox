// Shared contract owned by the MANAGER (P1). W2 implements it; W4's Finish & Hardware Package calls it.
using Toolbox.Core;

namespace Toolbox.Tools.CutSheets;

/// <summary>One schedule item that needs a submittal cut sheet.</summary>
public sealed record CutSheetItem(
    string Tag,          // "HW-04"
    string Category,     // Material | Hardware | Appliance | Plumbing
    string Title,        // description without maker/model
    string Mfr,
    string Model,
    string Finish,
    string EntryName);   // entry DWG / output file name without extension

public sealed record CutSheetRunResult(
    IReadOnlyList<WriteResult> Outputs,
    IReadOnlyList<string> FromLibrary,
    IReadOnlyList<string> Downloaded,
    IReadOnlyList<string> AiGenerated,
    IReadOnlyList<string> Skipped);    // e.g. PLEASE SPECIFY items, with reason

public interface ICutSheetBuilder
{
    /// <summary>
    /// Library first, then manufacturer PDF search, then AI GEN sheet; builds each submittal sheet
    /// (header strip) into the "6 Materials &amp; Hardware" subfolders and the two combined submittals,
    /// all through ctx.Writer. Shows a review gate listing misses before writing.
    /// </summary>
    Task<CutSheetRunResult> BuildAsync(ToolRunContext ctx, IReadOnlyList<CutSheetItem> items,
        string projectName, CancellationToken ct = default);
}
