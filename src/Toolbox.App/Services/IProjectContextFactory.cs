using Toolbox.Core;

namespace Toolbox.App.Services;

/// <summary>
/// App-local seam for opening a project (proposed for Toolbox.Core contracts; see W1 report).
/// </summary>
public interface IProjectContextFactory
{
    IProjectContext Open(string root);
}
