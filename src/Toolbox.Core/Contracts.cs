// Shared contracts owned by the MANAGER. Workers implement these; changing a signature
// needs manager approval (see docs/02-SWARM-PLAN.md).
namespace Toolbox.Core;

/// <summary>An open project: its root folder and resolved standard paths.</summary>
public interface IProjectContext
{
    string Root { get; }
    string Name { get; }
    /// <summary>Absolute path of a standard folder (see <see cref="FolderStandard"/>).</summary>
    string PathOf(string standardKey);
    /// <summary>Creates any standard folder that is missing. Never moves or renames user files.</summary>
    IReadOnlyList<string> EnsureStandardFolders();
}

/// <summary>Opens a project from a folder the user picked (walks up to the project root where it can).</summary>
public interface IProjectContextFactory
{
    IProjectContext Open(string root);
}

/// <summary>
/// The ONLY component allowed to write into a project folder.
/// If the target exists it is first moved to "&lt;folder&gt;\Archive\&lt;name&gt; (archived yyyy-MM-dd HHmm).&lt;ext&gt;".
/// Never deletes, never overwrites. Throws <see cref="SafeWriteException"/> if the archive move fails.
/// </summary>
public interface ISafeFileWriter
{
    /// <summary>Moves a finished temp file into place (archiving any existing target).</summary>
    Task<WriteResult> CommitAsync(string tempFile, string targetPath, CancellationToken ct = default);
    /// <summary>Writes bytes to the target via a temp file + CommitAsync.</summary>
    Task<WriteResult> WriteAllBytesAsync(string targetPath, byte[] data, CancellationToken ct = default);
    /// <summary>Creates a folder (and parents) if missing.</summary>
    void EnsureFolder(string path);
    /// <summary>
    /// Moves an existing project file to its "Archive\" folder WITHOUT writing a replacement
    /// (e.g. an entry DWG whose row was removed). Never deletes. Throws <see cref="SafeWriteException"/>
    /// if the file is missing, locked or can't be moved. Result: TargetPath = original path, ArchivedTo = new path.
    /// </summary>
    Task<WriteResult> ArchiveAsync(string path, CancellationToken ct = default) =>
        throw new NotSupportedException("This writer can't archive files on its own.");
}

/// <param name="TargetPath">Where the new file was saved.</param>
/// <param name="ArchivedTo">Where the previous version was moved, if there was one.</param>
/// <param name="CopyOf">Set when the intended file was open elsewhere: the new version was saved as a dated copy
/// next to it (TargetPath) and this original was left untouched.</param>
public sealed record WriteResult(string TargetPath, string? ArchivedTo, string? CopyOf = null);

public sealed class SafeWriteException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Scratch space outside project folders (%LOCALAPPDATA%\Toolbox\work\&lt;run&gt;). Deleting here is allowed.</summary>
public interface IWorkspace
{
    string NewRunFolder(string toolId);
    string TempFile(string runFolder, string extension);
}

/// <summary>Per-project run log (Drafting\1 Shop CAD Files\_Assets\_Toolbox\runs\&lt;user&gt;.jsonl). Never holds document text or pricing.</summary>
public interface IRunLog
{
    IRunScope Start(string toolId, IProjectContext project);
}

public interface IRunScope : IDisposable
{
    string RunId { get; }
    void Input(string path);
    /// <summary>An input with the role it plays for the tool (the input's label, e.g. "Arch drawing set"). Optional field in the log.</summary>
    void Input(string path, string? role) => Input(path);
    void Output(WriteResult result);
    void Gate(string gate, string decision);
    void Warning(string message);
    void Usage(string model, long inputTokens, long outputTokens, decimal costUsd);
    /// <summary>The estimate shown before Run (USD range), recorded with the run's actual spend. Optional.</summary>
    void Estimate(decimal lowUsd, decimal highUsd) { }
    void Complete();
    void Fail(Exception ex);
}

/// <summary>Company admin log (&lt;CompanyShared&gt;\Toolbox Admin\logs\&lt;user&gt;.jsonl), high level only.</summary>
public interface IAdminLog
{
    void Record(string action, string? project = null, string? detail = null);
}

/// <summary>Company + per-user app settings.</summary>
public sealed class AppSettings
{
    /// <summary>Company shared Egnyte folder (rules, templates, admin logs). Not job level. Set later.</summary>
    public string? CompanySharedFolder { get; set; }
    public string CutSheetLibrary { get; set; } =
        @"Z:\Shared\Edge\Engineering\Drafting and Engineering\Standard Cut Sheets\Claude Lib";
    public string Theme { get; set; } = "System"; // Light | Dark | System
    public string Channel { get; set; } = "beta"; // dev | beta | stable
    public List<string> RecentProjects { get; set; } = [];
    public bool IsAdmin { get; set; }
    public Dictionary<string, string> ModelOverrides { get; set; } = [];
    /// <summary>Which Anthropic key the user runs on: "company" (admin-issued) or "personal".</summary>
    public string KeySource { get; set; } = "company";
    /// <summary>The user's own monthly Claude budget in dollars; null = no limit.</summary>
    public decimal? MonthlyBudgetUsd { get; set; }
    /// <summary>Run asks first when its estimate is over this many dollars; null = never ask. Default $2.00.</summary>
    public decimal? ConfirmRunsOverUsd { get; set; } = ClaudeBudget.DefaultConfirmOverUsd;
}

public interface ISettingsStore
{
    AppSettings Load();
    void Save(AppSettings settings);
}

/// <summary>House rules: company standard merged with the project's Drafting\1 Shop CAD Files\_Assets\_Toolbox\rules.json overrides.</summary>
public interface IHouseRules
{
    HouseRules ForProject(IProjectContext project);
}

public sealed class HouseRules
{
    public bool PaintByOthers { get; set; } = true;          // "(PAINT BY OTHERS)" suffix
    public string UnknownValue { get; set; } = "PLEASE SPECIFY"; // never "TBD"
    public bool StainTmas { get; set; } = true;              // "TMAS" on stain/finish refs
    public bool RequireOakSpecies { get; set; } = true;      // WHITE OAK / RED OAK, ask if unknown
    public bool NeverFillMatlNumber { get; set; } = true;
    public double RowHeight { get; set; } = 20;
    public double WrappedRowHeight { get; set; } = 30;
    public Dictionary<string, string> Extra { get; set; } = [];
}

/// <summary>API key storage in Windows Credential Manager.</summary>
public interface IKeyStore
{
    string? GetApiKey();
    void SetApiKey(string key);
    void ClearApiKey();
    /// <summary>"company" or "personal".</summary>
    string KeySource { get; set; }
}

public sealed record DiagnosticResult(string Check, bool Ok, string Detail);

public interface IDiagnostics
{
    Task<IReadOnlyList<DiagnosticResult>> RunAsync(IProjectContext? project, CancellationToken ct = default);
    bool IsFullAutoCadAvailable(out string? accoreconsolePath);
    /// <summary>True if the file is an online-only / cloud placeholder (not hydrated).</summary>
    bool IsOnlineOnly(string path);
    bool IsLocked(string path);
}
