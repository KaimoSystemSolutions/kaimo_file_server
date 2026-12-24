using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Core.Storage;

namespace Kaimo_File_Server.Core.Services.CloudSync;

/// <summary>
/// Push runs with the previous run's index (see <see cref="SyncManifest.Files"/>): a folder whose
/// local entries all match it was not touched locally since that run, so its remote listing is
/// skipped and only its subfolders are descended. A folder with any difference is reconciled
/// exactly like a full run; with the mirror on, so is a folder in which an indexed entry is gone
/// locally (see CloudSyncEngine.PushMirror.cs). What the index cannot see (changes made directly
/// on the remote) is caught by the periodic full run, see
/// <see cref="Kaimo_File_Server.Core.Domain.CloudSyncAdvancedSettings.PushVerifyIntervalHours"/>.
/// </summary>
internal sealed partial class CloudSyncEngine
{
    /// <summary>
    /// Walks <paramref name="localDir"/> without listing the remote when every local entry
    /// matches the index. Otherwise returns no result, and the caller reconciles the folder
    /// normally with the local listing returned here (<c>null</c> when the folder could not be
    /// listed; the regular path then lists it again and reports the failure).
    /// </summary>
    /// <remarks>
    /// Unlike the regular path, this one does not sweep abandoned uploads: that housekeeping
    /// costs a write-permission check per folder, and the periodic full run still does it.
    /// </remarks>
    private async Task<((bool Local, bool Remote)? Result, List<FileMetadata>? Listing)> TryWalkUnchangedAsync(
        string remoteDir, string localDir)
    {
        if (_pushIndex is null)
            return (null, null);

        List<FileMetadata> items;
        try
        {
            items = await _local.ListAsync(localDir, _user);
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (null, null);
        }

        var synced = items.Where(item => IsSyncedEntry(item, $"{localDir}/{item.Name}")).ToList();
        if (!synced.All(item => IsIndexed(item, $"{localDir}/{item.Name}"))
            || HasIndexedEntryMissingLocally(localDir, items))
            return (null, items);

        // Same progress as the regular path: skipped files count as done, internal entries not at all.
        foreach (var skipped in items.Where(item => !item.IsDirectory && _options.ShouldSkip(item.Name, item.Size)))
            _progress.FileDone(skipped.Size);

        foreach (var item in synced)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            string localChild = $"{localDir}/{item.Name}";
            if (!item.IsDirectory)
            {
                RecordPushIndex(localChild, item);
                KeepUploadTime(localChild);
                _progress.FileDone(item.Size);
                continue;
            }

            string remoteChild = $"{remoteDir}/{item.Name}";
            _newManifest.Paths.Add(localChild);
            var changes = await SyncDirectoryAsync(remoteChild, localChild, isRoot: false, item);
            await StampDirectoryAsync(localChild, remoteChild, changes, item, remote: null);
        }

        return ((false, false), items);
    }

    /// <summary>
    /// Lists the remote root once even when the index will skip every folder: a deleted or
    /// unreachable target and an expired login then fail the run at once, as a full run does,
    /// instead of reporting success until the next full scan. The listing is cached, so a
    /// changed root folder is not fetched a second time.
    /// </summary>
    private async Task ProbeRemoteRootAsync(string remoteRoot)
    {
        if (_pushIndex is null)
            return;
        _remoteListings[remoteRoot] = await Guard(SyncEndpoint.Remote,
            () => ListRemoteWithRetryAsync(remoteRoot));
    }

    /// <summary>
    /// Whether a folder listed as missing remotely is one an indexed push must upload again
    /// (rather than one deleted locally mid-run, which is skipped).
    /// </summary>
    private bool IsRemoteFolderLostUnderIndex(SyncDirectoryMissingException missing, FileMetadata? localDirectory)
        => _pushIndex is not null && missing.Endpoint == SyncEndpoint.Remote && localDirectory is not null;

    /// <summary>Whether a push syncs this local entry at all (skip rules, internal namespaces).</summary>
    private bool IsSyncedEntry(FileMetadata item, string localPath)
        => ShareEntryPolicy.Classify(localPath).Kind == ShareEntryKind.Regular
           && (item.IsDirectory || !_options.ShouldSkip(item.Name, item.Size));

    private bool IsIndexed(FileMetadata item, string localPath)
        => item.IsDirectory
            ? _pushIndex!.Contains(localPath) && !_pushIndex.Files.ContainsKey(localPath)
            : _pushIndex!.IsUnchangedFile(localPath, item.Size, item.ModifiedAt);

    /// <summary>
    /// Push only: remembers the local state of a file that is now on the remote, so the next
    /// run can skip its folder. Other modes keep a plain path manifest.
    /// </summary>
    private void RecordPushIndex(string localPath, FileMetadata local)
    {
        if (_mode == SyncMode.Push)
            _newManifest.RecordFile(localPath, local.Size, local.ModifiedAt);
        else
            _newManifest.Paths.Add(localPath);
    }
}
