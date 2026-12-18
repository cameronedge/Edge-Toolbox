using System.Windows;
using System.Windows.Threading;
using Toolbox.App.ViewModels;
using Toolbox.Tools;

namespace Toolbox.App.Services;

/// <summary>Shows a review gate and returns the edited tables.</summary>
public interface IReviewPresenter
{
    Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct);
}

/// <summary>
/// The UI side of the tool contract. Tools run on a worker thread; every call is marshalled to the UI thread.
/// </summary>
public sealed class WpfToolHost(ToolPageViewModel page, ShellContext shell) : IToolHost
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

    private static Task<T> OnUi<T>(Func<Task<T>> action) =>
        Ui.CheckAccess() ? action() : Ui.InvokeAsync(action).Task.Unwrap();
}
