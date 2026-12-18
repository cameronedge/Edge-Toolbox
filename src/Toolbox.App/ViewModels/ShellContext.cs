using Toolbox.App.Services;
using Toolbox.Core;

namespace Toolbox.App.ViewModels;

/// <summary>Services shared by the shell's view models (resolved from DI).</summary>
public sealed class ShellContext(
    IDialogService dialogs,
    IDiagnostics diagnostics,
    IRunLog runLog,
    IAdminLog adminLog,
    ISafeFileWriter writer,
    IWorkspace workspace,
    IReviewPresenter review,
    UsageMeterViewModel usage)
{
    /// <summary>This month's Claude spend and the optional budget (status bar meter).</summary>
    public UsageMeterViewModel Usage { get; } = usage;
    public IDialogService Dialogs { get; } = dialogs;
    public IDiagnostics Diagnostics { get; } = diagnostics;
    public IRunLog RunLog { get; } = runLog;
    public IAdminLog AdminLog { get; } = adminLog;
    public ISafeFileWriter Writer { get; } = writer;
    public IWorkspace Workspace { get; } = workspace;
    public IReviewPresenter Review { get; } = review;
}
