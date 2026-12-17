using System.IO;
using Toolbox.Core;

namespace Toolbox.App.Stubs;

/// <summary>
/// STUB for IProjectContext (real one: W2). Resolves standard paths only; EnsureStandardFolders
/// deliberately creates nothing (the real one goes through SafeFileWriter.EnsureFolder).
/// </summary>
public sealed class StubProjectContext(string root) : IProjectContext
{
    public string Root { get; } = Path.GetFullPath(root);
    public string Name => Path.GetFileName(Root.TrimEnd('\\', '/'));
    public string PathOf(string standardKey) => Path.Combine(Root, FolderStandard.RelativePaths[standardKey]);
    public IReadOnlyList<string> EnsureStandardFolders() => [];
}

/// <summary>STUB factory. See the contract proposal (IProjectContextFactory) in the W1 report.</summary>
public sealed class StubProjectContextFactory : Services.IProjectContextFactory
{
    public IProjectContext Open(string root) => new StubProjectContext(root);
}
