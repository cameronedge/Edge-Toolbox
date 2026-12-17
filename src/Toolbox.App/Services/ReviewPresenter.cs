using CommunityToolkit.Mvvm.ComponentModel;
using Toolbox.App.ViewModels;
using Toolbox.Tools;

namespace Toolbox.App.Services;

/// <summary>Holds the active review gate; MainWindow shows it as a full-window overlay.</summary>
public sealed partial class ReviewPresenter : ObservableObject, IReviewPresenter
{
    [ObservableProperty] public partial ReviewViewModel? Current { get; private set; }

    public async Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct)
    {
        var vm = new ReviewViewModel(gate, tables);
        Current = vm;
        using var reg = ct.Register(vm.Abort);
        try { return await vm.Result; }
        finally { Current = null; }
    }
}
