using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Services.Versioning;

namespace Kaimo_File_Server.Infrastructure.Backup.Restic;

/// <summary>
/// Moves staged entries into a share. Missing entries are moved as a whole (a directory in
/// one atomic rename); existing directories are merged recursively; existing files follow the
/// conflict policy. Nothing in the destination is ever deleted. Entries at a virtual-share
/// mount path are never restored and are reported as skipped.
/// </summary>
internal sealed class RestoreMerge(
    string shareRoot,
    Guid shareId,
    BackupRestoreConflict conflict,
    IFileVersionService versions,
    string? userId,
    string renameSuffix,
    BackupRestoreOutcome outcome,
    IReadOnlyCollection<string>? mountPaths = null)
{
    private readonly IReadOnlyCollection<string> _mountPaths = mountPaths ?? [];

    /// <summary>What was put into the share so far, also when a later entry fails. A folder that was missing is one item.</summary>
    public List<(string Path, bool IsDirectory)> Restored { get; } = [];

    /// <summary>Destination paths that kept their current content (skipped or restored under a new name).</summary>
    public List<string> Untouched { get; } = [];

    /// <summary>
    /// Destination paths that existed before the restore and therefore keep their live permissions:
    /// merged folders, unchanged and overwritten files.
    /// </summary>
    public HashSet<string> Existing { get; } = new(StringComparer.Ordinal);

    public async Task MoveAsync(string source, string relativeDestination)
    {
        // A mount point exists only in the database; restored data must not claim its name.
        if (_mountPaths.Any(mount => ShareRelativePath.IsSameOrDescendant(mount, relativeDestination)))
        {
            outcome.SkippedItems.Add(relativeDestination);
            return;
        }

        var destination = Absolute(relativeDestination);
        var sourceIsDirectory = Directory.Exists(source);

        if (!Path.Exists(destination))
        {
            // One atomic move would carry the entries at a mount path along.
            if (sourceIsDirectory && _mountPaths.Any(mount => ShareRelativePath.IsSameOrDescendant(relativeDestination, mount)))
            {
                Directory.CreateDirectory(destination);
                Restored.Add((relativeDestination, true));
                await MoveChildrenAsync(source, relativeDestination);
                return;
            }

            if (sourceIsDirectory) Directory.Move(source, destination);
            else File.Move(source, destination);
            Restored.Add((relativeDestination, sourceIsDirectory));
            return;
        }

        if (sourceIsDirectory && Directory.Exists(destination))
        {
            Existing.Add(relativeDestination);
            await MoveChildrenAsync(source, relativeDestination);
            return;
        }

        // Same content as in the backup: nothing to restore, no version, no renamed copy.
        if (!sourceIsDirectory && File.Exists(destination) && await SameContentAsync(source, destination))
        {
            outcome.Unchanged++;
            Existing.Add(relativeDestination);
            return;
        }

        if (conflict == BackupRestoreConflict.Skip)
        {
            outcome.Skipped++;
            Untouched.Add(relativeDestination);
            return;
        }

        // A folder cannot replace a file (and vice versa) without deleting it: restore beside it.
        if (conflict == BackupRestoreConflict.Rename || sourceIsDirectory || Directory.Exists(destination))
        {
            RestoreBeside(source, relativeDestination, sourceIsDirectory);
            return;
        }

        VersionCaptureResult capture;
        await using (var current = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            capture = await versions.CaptureVersionAsync(shareId, relativeDestination, current, userId);

        // Overwriting is only safe when the live content stays recoverable from its history;
        // otherwise (excluded, too large, full pool) keep it and restore the backup copy beside
        // it. A share that is not versioned at all (outside every pool, versioning switched
        // off) has no history to protect: the explicit "Overwrite" choice applies.
        if (!capture.PreservesContent
            && capture.Outcome is not (VersionCaptureOutcome.NoPool or VersionCaptureOutcome.Disabled))
        {
            RestoreBeside(source, relativeDestination, sourceIsDirectory: false);
            return;
        }

        if (capture.Outcome == VersionCaptureOutcome.Created)
            outcome.VersionsCreated++;
        File.Move(source, destination, overwrite: true);
        Restored.Add((relativeDestination, false));
        outcome.Overwritten++;
        Existing.Add(relativeDestination);
    }

    private async Task MoveChildrenAsync(string source, string relativeDestination)
    {
        foreach (var child in Directory.EnumerateFileSystemEntries(source).ToList())
        {
            var name = Path.GetFileName(child);
            if (name.StartsWith(ShareEntryPolicy.InternalNamespacePrefix, StringComparison.Ordinal))
                continue;
            await MoveAsync(child, ShareRelativePath.Combine(relativeDestination, name));
        }
    }

    private void RestoreBeside(string source, string relativeDestination, bool sourceIsDirectory)
    {
        var renamedPath = RenamedPath(relativeDestination, !sourceIsDirectory);
        var renamed = Absolute(renamedPath);
        if (sourceIsDirectory) Directory.Move(source, renamed);
        else File.Move(source, renamed);
        Restored.Add((renamedPath, sourceIsDirectory));
        outcome.Renamed++;
        Untouched.Add(relativeDestination);
    }

    private static async Task<bool> SameContentAsync(string a, string b)
    {
        await using var first = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        await using var second = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (first.Length != second.Length)
            return false;
        var x = new byte[81920];
        var y = new byte[81920];
        int read;
        while ((read = await first.ReadAsync(x)) > 0)
        {
            await second.ReadExactlyAsync(y.AsMemory(0, read));
            if (!x.AsSpan(0, read).SequenceEqual(y.AsSpan(0, read)))
                return false;
        }
        return true;
    }

    /// <summary>"report (restored 2026-10-10).pdf", numbered if that exists too.</summary>
    private string RenamedPath(string relative, bool keepExtension)
    {
        var parent = ShareRelativePath.GetParent(relative);
        var name = ShareRelativePath.GetFileName(relative);
        var extension = keepExtension ? Path.GetExtension(name) : string.Empty;
        var stem = name[..^extension.Length];
        var candidate = ShareRelativePath.Combine(parent, stem + renameSuffix + extension);
        for (var n = 2; Path.Exists(Absolute(candidate)); n++)
            candidate = ShareRelativePath.Combine(parent, $"{stem}{renameSuffix} ({n}){extension}");
        return candidate;
    }

    private string Absolute(string relative)
        => ShareRelativePath.ToContainedAbsolutePath(shareRoot, relative, allowInternalNamespace: false);
}
