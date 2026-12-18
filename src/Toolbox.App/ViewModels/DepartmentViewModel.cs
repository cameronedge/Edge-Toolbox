using CommunityToolkit.Mvvm.Input;
using Toolbox.App.Services;
using Toolbox.Tools;

namespace Toolbox.App.ViewModels;

/// <summary>A ribbon button: a tool, or an admin section.</summary>
public abstract record RibbonButtonViewModel(IRelayCommand<RibbonButtonViewModel> Open)
{
    public abstract string Title { get; }
    public abstract string Glyph { get; }
    public abstract string Description { get; }
}

public sealed record ToolButtonViewModel(ITool Tool, IRelayCommand<RibbonButtonViewModel> Open) : RibbonButtonViewModel(Open)
{
    public override string Title => Tool.Info.Title;
    public override string Glyph => Icons.ForTool(Tool.Info.Id, Tool.Info.Icon);
    public override string Description => Tool.Info.Description;
}

public sealed record AdminButtonViewModel(string Section, string Icon, string Text, IRelayCommand<RibbonButtonViewModel> Open)
    : RibbonButtonViewModel(Open)
{
    public override string Title => Section;
    public override string Glyph => Icon;
    public override string Description => Text;
}

public sealed record ToolGroupViewModel(string Name, IReadOnlyList<RibbonButtonViewModel> Tools);

public sealed class DepartmentViewModel(Department department, IReadOnlyList<ToolGroupViewModel> groups)
{
    public Department Department { get; } = department;
    public string Name => Department switch
    {
        Department.ProjectManagement => "Project Management",
        _ => Department.ToString(),
    };
    public IReadOnlyList<ToolGroupViewModel> Groups { get; } = groups;

    /// <summary>Departments with no tools yet show "Coming soon".</summary>
    public bool IsPlaceholder => Groups.Count == 0;

    public string PlaceholderText => $"{Name} tools are coming soon. Beta 1 covers Engineering.";
}
