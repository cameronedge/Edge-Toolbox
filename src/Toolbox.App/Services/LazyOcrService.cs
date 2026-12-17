using Toolbox.Documents;
using Toolbox.Documents.Ocr;

namespace Toolbox.App.Services;

/// <summary>
/// Creates the Windows OCR engine on first use, so a PC without an OCR language still starts and can run
/// every tool that doesn't need OCR. The error surfaces only when a tool actually asks for OCR.
/// </summary>
public sealed class LazyOcrService : IOcrService
{
    private readonly Lazy<WindowsOcrService> _inner = new(() => new WindowsOcrService());

    public Task<IReadOnlyList<PdfWord>> ReadAsync(byte[] png, int page, double pxPerPt, CancellationToken ct = default,
        (double X, double Y)? origin = null) =>
        _inner.Value.ReadAsync(png, page, pxPerPt, ct, origin);
}
