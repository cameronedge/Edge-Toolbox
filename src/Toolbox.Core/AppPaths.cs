namespace Toolbox.Core;

/// <summary>Well-known local paths of the app. Everything here is per-user and outside project folders.</summary>
public static class AppPaths
{
    public const string AppFolderName = "EdgeToolbox";

    /// <summary>%LOCALAPPDATA%\EdgeToolbox</summary>
    public static string LocalRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppFolderName);

    /// <summary>%LOCALAPPDATA%\EdgeToolbox\work</summary>
    public static string WorkRoot => Path.Combine(LocalRoot, "work");

    /// <summary>"&lt;CompanySharedFolder&gt;\Toolbox Admin"</summary>
    public const string AdminFolderName = "Toolbox Admin";

    public static string? AdminFolder(string? companySharedFolder) =>
        string.IsNullOrWhiteSpace(companySharedFolder) ? null : Path.Combine(companySharedFolder, AdminFolderName);

    public static string AppVersion =>
        typeof(AppPaths).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>Makes a string safe as a single file-name segment.</summary>
    public static string SafeFileSegment(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var chars = s.Select(c => bad.Contains(c) ? '_' : c).ToArray();
        var r = new string(chars).Trim().TrimEnd('.');
        return r.Length == 0 ? "_" : r;
    }
}
