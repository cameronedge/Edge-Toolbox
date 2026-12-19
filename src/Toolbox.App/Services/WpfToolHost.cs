using System.Windows;
using System.Windows.Threading;
using Toolbox.App.ViewModels;
using Toolbox.Tools;
using Toolbox.Tools.WoSetup;

namespace Toolbox.App.Services;

/// <summary>Shows a review gate and returns the edited tables.</summary>
public interface IReviewPresenter
{
    Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct);
}

/// <summary>
/// The UI side of the tool contract. Tools run on a worker thread; every call is marshalled to the UI thread.
/// </summary>
public sealed class WpfToolHost(ToolPageViewModel page, ShellContext shell) : IToolHost, IWoSetupHost
{
    private static Dispatcher Ui => Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

    public void Progress(string message, double? fraction = null) =>
        Ui.BeginInvoke(() => page.ReportProgress(message, fraction));

    public Task<string> AskAsync(Question question, CancellationToken ct = default) =>
        OnUi(async () =>
        {
            page.RunProgress.WaitForUser("Waiting for your answer");
            try
            {
                var answer = await shell.Dialogs.AskAsync(question, ct);
                page.AppendLog($"Answer: {answer}");
                return answer;
            }
            finally { page.RunProgress.Resume(); }
        });

    public Task<bool> ConfirmAsync(string message, CancellationToken ct = default) =>
        OnUi(async () =>
        {
            page.RunProgress.WaitForUser("Waiting for your answer");
            try { return await shell.Dialogs.ConfirmAsync(message, ct); }
            finally { page.RunProgress.Resume(); }
        });

    public Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct = default) =>
        OnUi(async () =>
        {
            page.AppendLog($"Review: {gate}");
            page.RunProgress.WaitForUser("Waiting for your review");
            try
            {
                var r = await shell.Review.ReviewAsync(gate, tables, ct);
                page.AppendLog(r.Approved ? "Review approved." : "Review cancelled.");
                return r;
            }
            finally { page.RunProgress.Resume(); }
        });

    /// <summary>The WO Setup assignment panel; hosts whose presenter lacks it fall back to the review tables.</summary>
    public Task<WoAssignment?> AssignWorkOrdersAsync(WoSetupSession session, CancellationToken ct = default) =>
        OnUi(async () =>
        {
            if (shell.Review is not IWoSetupPresenter presenter)
                throw new NotSupportedException("This window can't show the WO assignment panel.");
            page.AppendLog("Review: WO assignment");
            page.RunProgress.WaitForUser("Waiting for the WO assignment");
            try
            {
                var r = await presenter.AssignAsync(session, ct);
                page.AppendLog(r is null ? "WO assignment cancelled." : $"WO assignment done: {r.WorkOrders.Count} WOs.");
                return r;
            }
            finally { page.RunProgress.Resume(); }
        });

    private static Task<T> OnUi<T>(Func<Task<T>> action) =>
        Ui.CheckAccess() ? action() : Ui.InvokeAsync(action).Task.Unwrap();
}
