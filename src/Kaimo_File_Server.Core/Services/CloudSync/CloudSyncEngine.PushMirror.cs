using Kaimo_File_Server.Core.Domain;

namespace Kaimo_File_Server.Core.Services.CloudSync;

/// <summary>
/// Push with <see cref="CloudSyncTransferOptions.PushMirror"/>: the remote becomes a mirror of
/// the local tree. Whatever exists only remotely in a folder the run lists is collected during
/// the walk and deleted after it, so a file moved locally reaches its new place before the old
/// copy disappears. An indexed push lists every folder in which an indexed entry is gone locally
/// (see <see cref="HasIndexedEntryMissingLocally"/>); items that only ever existed remotely in an
/// unchanged folder are removed by the next full run. An item that exists locally after all
/// (hidden from the sync user by permissions, or created mid-run) is never deleted remotely.
/// A run that would delete most of the remote deletes nothing (mass-deletion guard), e.g. when
/// the local share is suddenly empty because a mount is missing, or the remote folder is wrong.
/// </summary>
internal sealed partial class CloudSyncEngine
{
    /// <summary>The guard ignores runs deleting fewer files than this, whatever their share.</summary>
    internal const int MirrorGuardMinimumFiles = 20;

    /// <summary>The guard trips when a run would delete more than this share of the remote files.</summary>
    internal const double MirrorGuardMaximumShare = 0.5;

    // Deepest folder level counted below a folder about to be deleted (guards against link loops).
    private const int MirrorCountMaxDepth = 64;

    // Remote-only items of this run, deleted after the walk (see ApplyRemoteDeletesAsync).
    private readonly List<(CloudItemMeta Remote, string LocalPath, string RemotePath)> _pendingRemoteDeletes = [];

    // Remote files seen in the listings of this run; part of the guard's baseline.
    private int _remoteFilesSeen;

    // The previous index's entries by parent folder, built on first use.
    private ILookup<string, string>? _indexChildren;

    private bool MirrorsToRemote => _mode == SyncMode.Push && _options.PushMirror;

    /// <summary>Queues a remote-only item of a mirroring push for deletion after the walk.</summary>
    private (bool Local, bool Remote) QueueRemoteDelete(CloudItemMeta remote, string localChild, string remoteChild)
    {
        _pendingRemoteDeletes.Add((remote, localChild, remoteChild));
        return (false, false);
    }

    /// <summary>Counts the remote files of a listed folder towards the guard's baseline.</summary>
    private void NoteRemoteListing(IEnumerable<CloudItemMeta> listing)
    {
        if (MirrorsToRemote)
            _remoteFilesSeen += listing.Count(item => !item.IsDirectory);
    }

    /// <summary>
    /// Mirroring push with an index: whether an entry the index knows in <paramref name="localDir"/>
    /// is gone locally. The folder must then be listed remotely, so the deletion reaches the remote.
    /// </summary>
    private bool HasIndexedEntryMissingLocally(string localDir, IEnumerable<FileMetadata> localItems)
    {
        if (!MirrorsToRemote || _pushIndex is null)
            return false;

        _indexChildren ??= _pushIndex.Paths.ToLookup(ParentOf, NameOf, StringComparer.OrdinalIgnoreCase);
        var present = localItems.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _indexChildren[localDir].Any(name => !present.Contains(name));
    }

    /// <summary>
    /// Deletes the queued remote-only items, unless that would remove most of the remote (see
    /// <see cref="MirrorGuardMaximumShare"/>). An item that is not deleted stays in the manifest,
    /// so the next run checks it again instead of forgetting it.
    /// </summary>
    private async Task ApplyRemoteDeletesAsync(string localRoot)
    {
        if (_pendingRemoteDeletes.Count == 0)
            return;

        var weighed = new List<((CloudItemMeta Remote, string LocalPath, string RemotePath) Item, int Files)>();
        foreach (var pending in _pendingRemoteDeletes)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (await ExistsLocallyAsync(pending.LocalPath))
                continue;
            if (!pending.Remote.IsDirectory)
            {
                weighed.Add((pending, 1));
                continue;
            }

            try
            {
                weighed.Add((pending, await CountRemoteFilesAsync(pending.RemotePath, depth: 0)));
            }
            catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // Its size is unknown, so the guard cannot vouch for it: keep it for the next run.
                _failures?.Add(new SyncFailure(pending.RemotePath, SyncFailureOperation.List, exception.Message)
                {
                    LocalPath = pending.LocalPath
                });
                _newManifest.Paths.Add(pending.LocalPath);
            }
        }

        int toDelete = weighed.Sum(entry => entry.Files);
        int remoteFiles = Math.Max(_options.PushMirrorKnownFiles,
            _remoteFilesSeen + weighed.Where(entry => entry.Item.Remote.IsDirectory).Sum(entry => entry.Files));
        if (toDelete >= MirrorGuardMinimumFiles && toDelete > remoteFiles * MirrorGuardMaximumShare)
        {
            _failures?.Add(new SyncFailure(localRoot, SyncFailureOperation.Delete, string.Format(
                SyncProgress.Text("Web_CloudSync_MirrorGuard_Tripped",
                    "Deletions skipped: this run would delete {0} of {1} files on the remote. Check the local folder; nothing was deleted on the remote."),
                toDelete, remoteFiles)));
            foreach (var (item, _) in weighed)
                _newManifest.Paths.Add(item.LocalPath);
            return;
        }

        // Folders a deletion changed, local → remote path; the sync root itself is never stamped.
        var changedFolders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ((remote, localPath, remotePath), _) in weighed)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            _progress.Update(string.Format(SyncProgress.Text("Web_Jobs_CloudSync_Removing", "Removing {0}"), remote.Name));
            bool deleted = await TryTransferAsync(remotePath, SyncFailureOperation.Delete,
                () => _remote.DeleteAsync(remotePath, remote.IsDirectory, _cancellationToken),
                localPath: localPath);
            if (deleted)
            {
                _recorder?.Deleted(localPath, remote.IsDirectory, SyncRunDirection.ToRemote, remote.Size, remote.ModifiedAt);
                if (!string.Equals(ParentOf(localPath), localRoot, StringComparison.OrdinalIgnoreCase))
                    changedFolders.TryAdd(ParentOf(localPath), ParentOf(remotePath));
            }
            else
                _newManifest.Paths.Add(localPath);
        }

        await RestampFoldersAsync(changedFolders);
    }

    /// <summary>
    /// The walk already gave each folder the local time, but deleting a child afterwards moved
    /// the remote folder's time to "now": stamp those folders again (best-effort, like the walk).
    /// </summary>
    private async Task RestampFoldersAsync(IReadOnlyDictionary<string, string> changedFolders)
    {
        foreach (var (localDir, remoteDir) in changedFolders)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            FileMetadata? local;
            try
            {
                local = await _local.FindEntryAsync(localDir, _user);
            }
            catch (Exception) when (!_cancellationToken.IsCancellationRequested)
            {
                continue;
            }
            if (local is { IsDirectory: true })
                await StampDirectoryAsync(localDir, remoteDir, (false, true), local, remote: null);
        }
    }

    /// <summary>
    /// Whether a remote-only item does exist locally after all: hidden from the sync user's
    /// listing by permissions, or created after its folder was listed. Neither is a local
    /// deletion, so its remote copy stays. When that cannot be told, it stays too.
    /// </summary>
    private async Task<bool> ExistsLocallyAsync(string localPath)
    {
        try
        {
            return await _local.EntryExistsForSyncAsync(localPath, _user);
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>Counts the files below a remote folder that is about to be deleted.</summary>
    private async Task<int> CountRemoteFilesAsync(string remoteDir, int depth)
    {
        var listing = _remoteListings.TryGetValue(remoteDir, out var cached)
            ? cached
            : await ListRemoteWithRetryAsync(remoteDir);

        int files = 0;
        foreach (var item in listing)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (!item.IsDirectory)
                files++;
            else if (depth < MirrorCountMaxDepth)
                files += await CountRemoteFilesAsync($"{remoteDir}/{item.Name}", depth + 1);
        }
        return files;
    }

    private static string ParentOf(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];
}
