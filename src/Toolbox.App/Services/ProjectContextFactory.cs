using Toolbox.Core;

namespace Toolbox.App.Services;

/// <summary>Opens a project with the real Core ProjectContext (walks up to the folder holding "Drafting").</summary>
public sealed class ProjectContextFactory : IProjectContextFactory
{
    public IProjectContext Open(string root) => ProjectLocator.TryOpen(root) ?? new ProjectContext(root);
}
