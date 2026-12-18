namespace Toolbox.Core;

/// <summary>
/// The only component that writes into project folders (docs/01-SPEC.md section 6).
/// <list type="bullet">
/// <item>An existing target is first MOVED to "&lt;folder&gt;\Archive\&lt;name&gt; (archived yyyy-MM-dd HHmm).&lt;ext&gt;",
///       with " (2)", " (3)"... if that name is taken. Nothing is ever deleted or overwritten.</item>
/// <item>If the target is open in another program (or held by Egnyte), or the archive move fails, a
///       <see cref="SafeWriteException"/> is thrown and the original stays exactly where it was.</item>
/// <item>Across volumes the new file is first copied to a hidden staging name in the target folder and
///       then renamed, so a half-copied file never takes the target name.</item>
/// </list>
/// </summary>
public sealed class SafeFileWriter : ISafeFileWriter
{
    public const string ArchiveFolderName = "Archive";
    private const string StagingPrefix = ".~tbx-";
    private readonly Func<DateTime> _clock;

    /// <param name="clock">Local time source for the archive stamp (tests inject a fixed clock).</param>
    public SafeFileWriter(Func<DateTime>? clock = null) => _clock = clock ?? (() => DateTime.Now);

    /// <summary>Test hook: take the cross-volume path (copy to staging + rename) even on one volume.</summary>
    internal bool ForceCrossVolume { get; set; }

    public void EnsureFolder(string path)
    {
        try { Directory.CreateDirectory(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new SafeWriteException($"Couldn't create the folder \"{path}\". {e.Message}", e);
        }
    }

    public async Task<WriteResult> WriteAllBytesAsync(string targetPath, byte[] data, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        var target = Path.GetFullPath(targetPath);
        var folder = Path.GetDirectoryName(target)!;
        EnsureFolder(folder);
        var staging = NewStagingPath(folder);
        try
        {
            // CreateNew: the staging name is brand new, never an existing file.
            await using (var fs = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await fs.WriteAsync(data, ct);
            HideQuietly(staging);
            return Place(staging, target, ct);
        }
        catch
        {
            RemoveOwnStaging(staging);
            throw;
        }
    }

    public async Task<WriteResult> CommitAsync(string tempFile, string targetPath, CancellationToken ct = default)
    {
        var temp = Path.GetFullPath(tempFile);
        var target = Path.GetFullPath(targetPath);
        if (!File.Exists(temp)) throw new SafeWriteException($"The new file \"{temp}\" wasn't found, so nothing was written.");
        if (string.Equals(temp, target, StringComparison.OrdinalIgnoreCase))
            throw new SafeWriteException("The new file and the target are the same file.");
        if (Directory.Exists(target)) throw new SafeWriteException($"\"{target}\" is a folder, not a file.");

        var folder = Path.GetDirectoryName(target)!;
        EnsureFolder(folder);
        ct.ThrowIfCancellationRequested();

        if (!ForceCrossVolume && SameVolume(temp, target))
            return Place(temp, target, ct); // rename: atomic on one volume; temp stays in the work folder on failure

        // Across volumes: copy to a hidden staging file next to the target, then rename.
        var staging = NewStagingPath(folder);
        try
        {
            await using (var src = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            await using (var dst = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await src.CopyToAsync(dst, ct);
            HideQuietly(staging);
            return Place(staging, target, ct);
        }
        catch (Exception e) when (e is not SafeWriteException and not OperationCanceledException)
        {
            RemoveOwnStaging(staging);
            throw new SafeWriteException($"Couldn't copy the new file into \"{folder}\". {e.Message}", e);
        }
        catch
        {
            RemoveOwnStaging(staging);
            throw;
        }
    }

    public Task<WriteResult> ArchiveAsync(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var target = Path.GetFullPath(path);
        if (!File.Exists(target)) throw new SafeWriteException($"\"{Path.GetFileName(target)}\" wasn't found, so nothing was archived.");
        EnsureNotLocked(target);
        var archivedTo = MoveToArchive(target);
        return Task.FromResult(new WriteResult(target, archivedTo));
    }

    /// <summary>The archive path an existing file would be moved to now (does not move anything).</summary>
    public string ArchivePathFor(string targetPath)
    {
        var target = Path.GetFullPath(targetPath);
        var archiveDir = Path.Combine(Path.GetDirectoryName(target)!, ArchiveFolderName);
        var stem = Path.GetFileNameWithoutExtension(target);
        var ext = Path.GetExtension(target);
        var stamp = _clock().ToString("yyyy-MM-dd HHmm", System.Globalization.CultureInfo.InvariantCulture);
        var baseName = $"{stem} (archived {stamp})";
        var candidate = Path.Combine(archiveDir, baseName + ext);
        for (var n = 2; File.Exists(candidate) || Directory.Exists(candidate); n++)
            candidate = Path.Combine(archiveDir, $"{baseName} ({n}){ext}");
        return candidate;
    }

    // ---- internals ----

    /// <summary>The name a new version is saved under when the target is open elsewhere (does not write anything).</summary>
    public string CopyPathFor(string targetPath)
    {
        var target = Path.GetFullPath(targetPath);
        var dir = Path.GetDirectoryName(target)!;
        var stem = Path.GetFileNameWithoutExtension(target);
        var ext = Path.GetExtension(target);
        var stamp = _clock().ToString("yyyy-MM-dd HHmm", System.Globalization.CultureInfo.InvariantCulture);
        var baseName = $"{stem} (copy {stamp})";
        var candidate = Path.Combine(dir, baseName + ext);
        for (var n = 2; File.Exists(candidate) || Directory.Exists(candidate); n++)
            candidate = Path.Combine(dir, $"{baseName} ({n}){ext}");
        return candidate;
    }

    /// <summary>
    /// Archives an existing target, then renames <paramref name="source"/> onto the target name. If the target is
    /// open in another program (Revu, Excel, AutoCAD, an Egnyte sync), the original is left alone and the new
    /// version is saved next to it as "&lt;name&gt; (copy yyyy-MM-dd HHmm).&lt;ext&gt;" instead.
    /// </summary>
    private WriteResult Place(string source, string target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? archivedTo = null;
        string? copyOf = null;
        if (File.Exists(target))
        {
            if (IsOpenElsewhere(target))
            {
                copyOf = target;
                target = CopyPathFor(target);
            }
            else
            {
                EnsureNotLocked(target);
                archivedTo = MoveToArchive(target);
            }
        }

        try
        {
            File.Move(source, target); // no overwrite: the target name is free at this point
            if (Path.GetFileName(source).StartsWith(StagingPrefix, StringComparison.Ordinal))
            {
                try { File.SetAttributes(target, File.GetAttributes(target) & ~FileAttributes.Hidden); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            return new WriteResult(target, archivedTo, copyOf);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Put the original back so the folder looks exactly as before.
            var restored = false;
            if (archivedTo is not null && !File.Exists(target))
            {
                try { File.Move(archivedTo, target); restored = true; }
                catch (Exception) { /* left in Archive; reported below */ }
            }
            var where = archivedTo is null ? "" :
                restored ? " The original file was left in place." : $" The original file is safe in \"{archivedTo}\".";
            throw new SafeWriteException($"Couldn't save \"{Path.GetFileName(target)}\". {e.Message}{where}", e);
        }
    }

    /// <summary>True when another program holds the file open (a sharing violation), not for permission problems.</summary>
    private static bool IsOpenElsewhere(string target)
    {
        try
        {
            using var _ = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (UnauthorizedAccessException) { return false; } // reported by EnsureNotLocked
        catch (IOException) { return File.Exists(target); }
    }

    private static void EnsureNotLocked(string target)
    {
        try
        {
            using var _ = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None);
        }
        catch (IOException e)
        {
            throw new SafeWriteException(
                $"\"{Path.GetFileName(target)}\" is open in another program (or Egnyte is syncing it). " +
                "Close it and try again. Nothing was changed.", e);
        }
        catch (UnauthorizedAccessException e)
        {
            throw new SafeWriteException(
                $"You don't have permission to replace \"{Path.GetFileName(target)}\". Nothing was changed.", e);
        }
    }

    private string MoveToArchive(string target)
    {
        var archiveDir = Path.Combine(Path.GetDirectoryName(target)!, ArchiveFolderName);
        try { Directory.CreateDirectory(archiveDir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new SafeWriteException($"Couldn't create the Archive folder next to \"{Path.GetFileName(target)}\". Nothing was changed.", e);
        }

        for (var attempt = 0; ; attempt++)
        {
            var archivePath = ArchivePathFor(target);
            try
            {
                File.Move(target, archivePath); // no overwrite
                return archivePath;
            }
            catch (IOException) when (attempt < 5 && File.Exists(archivePath) && File.Exists(target))
            {
                // Someone took that archive name in the meantime: pick the next one.
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new SafeWriteException(
                    $"Couldn't move the old \"{Path.GetFileName(target)}\" to Archive, so it was not replaced. " +
                    $"It may be open in another program or held by Egnyte. Nothing was changed. ({e.Message})", e);
            }
        }
    }

    private static bool SameVolume(string a, string b) =>
        string.Equals(Path.GetPathRoot(a), Path.GetPathRoot(b), StringComparison.OrdinalIgnoreCase);

    private static string NewStagingPath(string folder) =>
        Path.Combine(folder, $"{StagingPrefix}{Guid.NewGuid():N}.tmp");

    private static void HideQuietly(string path)
    {
        try { File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Removes a staging file THIS writer created a moment ago (hidden ".~tbx-&lt;guid&gt;.tmp") after a failed copy.
    /// It is never a user file: the name is checked before anything is removed.
    /// </summary>
    private static void RemoveOwnStaging(string staging)
    {
        if (!Path.GetFileName(staging).StartsWith(StagingPrefix, StringComparison.Ordinal)) return;
        try { if (File.Exists(staging)) File.Delete(staging); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
