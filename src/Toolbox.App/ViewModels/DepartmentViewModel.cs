using CommunityToolkit.Mvvm.Input;
using Toolbox.App.Services;
using Toolbox.Tools;

namespace Toolbox.App.ViewModels;

public sealed record ToolButtonViewModel(ITool Tool, IRelayCommand<ToolButtonViewModel> Open)
{
    public string Title => Tool.Info.Title;
    public string Glyph => Icons.Glyph(Tool.Info.Icon);
    public string Description => Tool.Info.Description;
}

public sealed record ToolGroupViewModel(string Name, IReadOnlyList<ToolButtonViewModel> Tools);

public sealed class DepartmentViewModel(Department department, IReadOnlyList<ToolGroupViewModel> groups)
{
    public Department Department { get; } = department;
    public string Name => Department switch
    {
        Department.ProjectManagement => "Project Management",
        _ => Department.ToString(),
    };
    public IReadOnlyList<ToolGroupViewModel> Groups { get; } = groups;

    /// <summary>Only Engineering (and Admin, once built) has tools in beta 1; the rest show "Coming soon".</summary>
    public bool IsPlaceholder => Groups.Count == 0;

    public string PlaceholderText => Department == Department.Admin
        ? "The admin toolbox (usage and cost, keys, house rules, diagnostics, logs) is coming in a later phase."
        : $"{Name} tools are coming soon. Beta 1 covers Engineering.";
}
