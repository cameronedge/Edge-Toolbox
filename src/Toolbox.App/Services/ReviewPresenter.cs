using CommunityToolkit.Mvvm.ComponentModel;
using Toolbox.App.ViewModels;
using Toolbox.Tools;
using Toolbox.Tools.WoSetup;

namespace Toolbox.App.Services;

/// <summary>Shows the WO Setup assignment panel (a review gate of its own).</summary>
public interface IWoSetupPresenter
{
    Task<WoAssignment?> AssignAsync(WoSetupSession session, CancellationToken ct);
}

/// <summary>Holds the active review gate; MainWindow shows it as a full-window overlay.</summary>
public sealed partial class ReviewPresenter : ObservableObject, IReviewPresenter, IWoSetupPresenter
{
    [ObservableProperty] public partial ReviewViewModel? Current { get; private set; }

    /// <summary>The WO Setup assignment panel while it is open.</summary>
    [ObservableProperty] public partial WoSetupViewModel? WoSetup { get; private set; }

    public async Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct)
    {
        var vm = new ReviewViewModel(gate, tables);
        Current = vm;
        using var reg = ct.Register(vm.Abort);
        try { return await vm.Result; }
        finally { Current = null; }
    }

    public async Task<WoAssignment?> AssignAsync(WoSetupSession session, CancellationToken ct)
    {
        var vm = new WoSetupViewModel(session);
        WoSetup = vm;
        using var reg = ct.Register(vm.Abort);
        try { return await vm.Result; }
        finally { WoSetup = null; }
    }
}
