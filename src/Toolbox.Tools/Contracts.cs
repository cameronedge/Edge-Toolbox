// Shared contracts owned by the MANAGER. The UI (Toolbox.App) only talks to tools through these.
using Toolbox.Core;

namespace Toolbox.Tools;

public enum Department { Estimating, ProjectManagement, Engineering, Production, Install, Admin }

/// <summary>A document the tool asks the user for. The locator pre-selects a file; the user confirms or browses.</summary>
public sealed record InputSpec(
    string Key,
    string Label,                 // "Arch drawing set (combined PDF)"
    string[] Extensions,          // [".pdf"]
    string? StandardFolder,       // FolderStandard key to search
    string? NamePattern,          // e.g. "*DRAWINGS*.pdf"
    bool Required = true,
    bool PickLargestOrNewest = true);

public sealed record ToolInfo(
    string Id, Department Department, string Group, string Title, string Description,
    string Icon, bool NeedsFullAutoCad, IReadOnlyList<InputSpec> Inputs);

/// <summary>A question shown as a dialog (e.g. oak species, handing source).</summary>
public sealed record Question(string Id, string Text, IReadOnlyList<string> Options, bool AllowOther = true);

/// <summary>An editable table shown at a review gate.</summary>
public sealed class ReviewTable
{
    public required string Title { get; init; }
    public required IReadOnlyList<string> Columns { get; init; }
    public required List<Dictionary<string, string>> Rows { get; init; }
    /// <summary>Row index -> flag message (shown highlighted).</summary>
    public Dictionary<int, string> Flags { get; init; } = [];
    public IReadOnlyList<string> ReadOnlyColumns { get; init; } = [];
}

public sealed record ReviewResult(bool Approved, IReadOnlyList<ReviewTable> Tables);

/// <summary>Implemented by the UI. Tools call it for progress, questions and review gates.</summary>
public interface IToolHost
{
    void Progress(string message, double? fraction = null);
    Task<string> AskAsync(Question question, CancellationToken ct = default);
    Task<ReviewResult> ReviewAsync(string gate, IReadOnlyList<ReviewTable> tables, CancellationToken ct = default);
    Task<bool> ConfirmAsync(string message, CancellationToken ct = default);
}

public sealed class ToolRunContext
{
    public required IProjectContext Project { get; init; }
    public required IReadOnlyDictionary<string, string> Inputs { get; init; } // InputSpec.Key -> path
    public required IToolHost Host { get; init; }
    public required IRunScope Log { get; init; }
    public required ISafeFileWriter Writer { get; init; }
    public required string WorkFolder { get; init; }
    public IReadOnlyDictionary<string, string> Options { get; init; } = new Dictionary<string, string>();
    /// <summary>Structured progress for the progress bar (counts, indeterminate waits). Defaults to a no-op.</summary>
    public IStepProgress Progress { get; init; } = NullStepProgress.Instance;
}

public sealed record ToolOutcome(bool Ok, string Summary, IReadOnlyList<WriteResult> Outputs);

public interface ITool
{
    ToolInfo Info { get; }
    Task<ToolOutcome> RunAsync(ToolRunContext ctx, CancellationToken ct = default);
}
