using Toolbox.Tools.Scope;

namespace Toolbox.Tools.Materials;

/// <summary>
/// Scope Check for the finish schedule: the material and hardware tags Edge carries, proposed from the narrative and the
/// schedule's vector text (free), confirmed on the tool page and saved as scope.json. A run with the confirmed scope
/// reads only those tags (allow-list prompt v3, row bands where the vector text places the rows), reads the takeoff
/// only once and only for what the scope leaves open, and lists what it left out on an "Out of scope" sheet.
/// </summary>
public sealed partial class FinishHardwarePackageTool : IScopeAware
{
    public ScopeDomain ScopeDomain => ScopeDomain.Finish;

    public Task<ScopeProposal?> ProposeScopeAsync(CostEstimateContext ctx, CancellationToken ct = default) => Task.Run(() =>
    {
        if (!ctx.Inputs.TryGetValue(InputPdf, out var pdfPath) || !File.Exists(pdfPath)) return (ScopeProposal?)null;
        using var doc = pdf.Open(pdfPath);
        var pages = FinishSheetFinder.FindScheduleSheets(doc, ct).Where(c => c.Use).Select(c => c.PageIndex).ToList();
        var inv = ScheduleInventory.ForFinish(doc, pages);
        ctx.Inputs.TryGetValue(InputNarrative, out var narrative);
        var fromNarrative = ScopeBuilder.FromNarrative(excel, narrative, ctx.Project);
        var p = ScopeBuilder.Propose(ScopeDomain.Finish, ScopeStore.Load(ctx.Project), fromNarrative, inv);
        if (pages.Count == 0) p.Notes.Add("No finish schedule sheet was found in the PDF.");
        if (!string.IsNullOrWhiteSpace(narrative) && fromNarrative is null)
            p.Notes.Add("The narrative's columns need a question first, so it was not read here; the run asks it.");
        return (ScopeProposal?)p;
    }, ct);
}
