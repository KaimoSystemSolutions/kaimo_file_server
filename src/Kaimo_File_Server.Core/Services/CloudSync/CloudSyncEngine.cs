using System.Collections.Concurrent;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Services.ExternalStorage;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Core.Storage;

namespace Kaimo_File_Server.Core.Services.CloudSync;

/// <summary>
/// One synchronization run of a local/remote directory pair (see
/// <see cref="ICloudConnection.SyncAsync"/>). Holds the per-run state (endpoints, mode,
/// options, manifests, failure sink, progress, cancellation) so the recursive
/// reconciliation only passes the paths it works on. Single use: create one per run.
/// </summary>
internal sealed partial class CloudSyncEngine
{
    // Upper bound for any provider's parallel listings, whatever it declares.
    private const int MaxListConcurrency = 16;

    private readonly ICloudConnection _remote;
    private readonly IFileService _local;
    private readonly UserContext _user;
    private readonly SyncMode _mode;
    private readonly CloudSyncTransferOptions _options;

    // Paths present after the previous run (null unless delete propagation is active). An
    // item on only one side that appears here was deleted on the other endpoint; one that
    // does not is newly created.
    private readonly SyncManifest? _previousManifest;

    // Push only: the previous run's index; folders that match it are not listed remotely.
    private readonly SyncManifest? _pushIndex;

    // The previous run's server times of uploaded files (independent of deletions and push index).
    private readonly SyncManifest? _uploadTimes;

    // Accumulator for every path that remains present after this run.
    private readonly SyncManifest _newManifest = new();

    private readonly ICollection<SyncFailure>? _failures;

    // Change log of this run (see SyncRunRecorder); records successful changes only.
    private readonly SyncRunRecorder? _recorder;
    private readonly SyncProgress _progress;
    private readonly CancellationToken _cancellationToken;

    // The size pre-scan already walks the remote tree; capture every listing
    // it produces so reconciliation reuses them instead of re-listing the
    // whole remote tree a second time (one network round-trip per directory).
    // ponytail: holds the full remote tree's metadata in memory for the run;
    // fuse listing and reconciliation into one streaming walk if that ever
    // matters on very large trees.
    private readonly ConcurrentDictionary<string, IReadOnlyList<CloudItemMeta>> _remoteListings =
        new(StringComparer.OrdinalIgnoreCase);

    // Caps the pre-scan's parallel folder listings at what the provider allows.
    private readonly SemaphoreSlim _listGate;

    public CloudSyncEngine(
        ICloudConnection remote,
        IFileService local,
        UserContext user,
        SyncMode mode,
        CloudSyncTransferOptions? transferOptions,
        SyncManifest? previousManifest,
        Action<string?, int>? reportProgress,
        ICollection<SyncFailure>? failures,
        CancellationToken cancellationToken)
    {
        _remote = remote;
        _local = local;
        _user = user;
        _mode = mode;
        _options = transferOptions ?? new CloudSyncTransferOptions(null);
        _failures = failures;
        _recorder = _options.Recorder;
        _progress = new SyncProgress { Report = reportProgress };
        _cancellationToken = cancellationToken;
        _listGate = new SemaphoreSlim(Math.Clamp(remote.ListConcurrency, 1, MaxListConcurrency));

        // A manifest of the converged state is maintained for every two-way run,
        // even when delete propagation is off, so that enabling the option later
        // has a baseline immediately instead of wasting the first run establishing
        // one. The previous manifest is only *consulted* (to delete) when the
        // option is on; otherwise deletions are ignored and items are copied.
        // Pull and push also build one — not for delete propagation, but so the file
        // browser can tell a remote-backed item (present here) from a local-only one
        // (absent) and flag the latter as "won't be uploaded" / "pending upload"
        // instead of trusting its (possibly preserved, older) write time.
        bool applyDeletions = _options.SyncDeletions && mode == SyncMode.TwoWay;
        _previousManifest = applyDeletions ? previousManifest : null;
        _pushIndex = mode == SyncMode.Push ? previousManifest : null;
        _uploadTimes = _options.UploadTimes ?? previousManifest;
    }

    /// <summary>Runs the synchronization and returns the manifest of the converged state.</summary>
    public async Task<SyncManifest?> RunAsync(string remotePath, string localPath)
    {
        _cancellationToken.ThrowIfCancellationRequested();

        _progress.TotalBytes = _mode switch
        {
            SyncMode.Push => await LocalSizeAsync(localPath),
            SyncMode.Pull => await Guard(SyncEndpoint.Remote,
                () => ListRemoteTreeAsync(remotePath)),
            SyncMode.TwoWay => Math.Max(
                await LocalSizeAsync(localPath),
                await Guard(SyncEndpoint.Remote,
                    () => ListRemoteTreeAsync(remotePath))),
            _ => 0
        };

        _cancellationToken.ThrowIfCancellationRequested();
        await ProbeRemoteRootAsync(remotePath.TrimEnd('/'));

        _progress.Update(SyncProgress.Text("Web_Jobs_CloudSync_Comparing", "Comparing files…"));

        try
        {
            await SyncDirectoryAsync(remotePath.TrimEnd('/'), localPath.TrimEnd('/'), isRoot: true);
            // Push mirror: remote-only items go only after every upload of this run.
            await ApplyRemoteDeletesAsync(localPath.TrimEnd('/'));
        }
        catch
        {
            _options.Interrupted?.Invoke(_newManifest);
            throw;
        }

        return _newManifest;
    }

    // The local size walk reports no intermediate counts, so announce it at least.
    private Task<long> LocalSizeAsync(string localPath)
    {
        _progress.ReportPhase(SyncProgress.Text("Web_Jobs_CloudSync_LocalSize", "Calculating local size…"));
        return Guard(SyncEndpoint.Local, () => _local.GetDirectorySizeAsync(localPath, _user));
    }

    /// <summary>
    /// Lists the remote tree once, caching every directory's listing by path and
    /// returning the total byte size, so reconciliation reuses these listings instead
    /// of fetching each folder a second time. Uses the provider's whole-tree listing
    /// when it offers one, otherwise lists folders in parallel up to its limit.
    /// </summary>
    private async Task<long> ListRemoteTreeAsync(string remoteDir)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        // Match the exact path SyncDirectoryAsync lists and looks up by, so the cache
        // hits: the trimmed directory at the root and "{dir}/{name}" for children,
        // never the provider's own item.Path (which may be normalized differently).
        string root = remoteDir.TrimEnd('/');
        if (await TryListWholeTreeAsync(root))
            return _remoteListings.Values.SelectMany(items => items)
                .Where(item => !item.IsDirectory).Sum(item => item.Size);
        return await ListRemoteSubtreeAsync(root, isRoot: true);
    }

    /// <summary>
    /// Fills the cache from one whole-tree listing. Any failure falls back to the
    /// per-folder walk, which reports a broken folder precisely instead of failing all.
    /// </summary>
    private async Task<bool> TryListWholeTreeAsync(string root)
    {
        IReadOnlyDictionary<string, IReadOnlyList<CloudItemMeta>>? tree;
        // One call yields no intermediate counts and may run for minutes on a large or slow
        // remote, so announce the scan before it starts.
        _progress.ReportPhase(SyncProgress.Text("Web_Jobs_CloudSync_RemoteTreeScan", "Scanning remote folder…"));
        try
        {
            tree = await _remote.TryListTreeAsync(root, _cancellationToken);
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
        if (tree is null || !tree.ContainsKey(""))
            return false;

        // Parents first, so a folder linking back to an ancestor is caught before its repetitions.
        foreach (var (relative, items) in tree.OrderBy(pair => pair.Key.Length == 0 ? 0 : 1 + pair.Key.Count(c => c == '/')))
        {
            string dir = relative.Length == 0 ? root : $"{root}/{relative}";
            if (IsBelowRemoteLoop(dir) || IsRemoteLoop(dir, items))
                continue;
            _remoteListings[dir] = items;
        }
        _progress.Scanned(_remoteListings.Values.SelectMany(items => items));
        return true;
    }

    /// <summary>
    /// Lists one folder and, in parallel, its subfolders. A folder below the root that
    /// cannot be listed stays out of the cache: reconciliation lists it again and records
    /// the failure, so one broken folder cannot abort the run. A root failure propagates.
    /// </summary>
    private async Task<long> ListRemoteSubtreeAsync(string dir, bool isRoot)
    {
        IReadOnlyList<CloudItemMeta> items;
        await _listGate.WaitAsync(_cancellationToken);
        try
        {
            items = await ListRemoteWithRetryAsync(dir);
        }
        catch (Exception) when (!isRoot && !_cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        finally
        {
            _listGate.Release();
        }

        if (IsRemoteLoop(dir, items))
            return 0;
        _remoteListings[dir] = items;
        lock (_progress)
            _progress.Scanned(items);

        var subtrees = items.Where(item => item.IsDirectory)
            .Select(item => ListRemoteSubtreeAsync($"{dir}/{item.Name}", isRoot: false));
        return items.Where(item => !item.IsDirectory).Sum(item => item.Size)
               + (await Task.WhenAll(subtrees)).Sum();
    }

    /// <summary>
    /// Lists one remote folder, retrying transient faults (throttling, network blips) with
    /// exponential back-off. A missing or denied folder fails at once.
    /// </summary>
    // ponytail: fixed back-off, Retry-After is ignored; honor it if a provider throttles harder.
    private async Task<IReadOnlyList<CloudItemMeta>> ListRemoteWithRetryAsync(string dir)
    {
        const int maxAttempts = 5;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await _remote.ListAsync(dir, _cancellationToken);
            }
            catch (Exception exception) when (attempt < maxAttempts
                                              && !_cancellationToken.IsCancellationRequested
                                              && IsTransient(exception)
                                              && exception is not (DirectoryNotFoundException
                                                  or FileNotFoundException
                                                  or RemoteStorageAccessDeniedException))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500 << (attempt - 1)), _cancellationToken);
            }
        }
    }

    /// <summary>
    /// Tags a "directory no longer exists" failure with the endpoint it came from
    /// so the health surface can report a specific cause (local vs remote folder
    /// removed) instead of a generic sync failure. Other exceptions propagate
    /// unchanged.
    /// </summary>
    private static async Task<T> Guard<T>(SyncEndpoint endpoint, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (DirectoryNotFoundException exception)
        {
            throw new SyncDirectoryMissingException(endpoint, exception);
        }
    }

    /// <summary>
    /// A local creation time, or <c>null</c> when storage reported none (<see cref="DateTime.MinValue"/>).
    /// </summary>
    private static DateTime? KnownCreatedAt(FileMetadata local)
        => local.CreatedAt > DateTime.MinValue ? local.CreatedAt : null;

    /// <summary>
    /// The source creation time an overwrite should stamp, or <c>null</c> to keep the target's.
    /// A later source time is no better: Google Drive keeps the first-upload time as creation time,
    /// OneDrive reports the upload time for items pushed without one, and a copy synced before
    /// creation times were carried shows the time of that sync.
    /// </summary>
    private static DateTime? EarlierCreatedAt(DateTime? source, DateTime? target)
        => source is { } created && (target is not { } existing || created < existing) ? created : null;

    /// <summary>
    /// Compares timestamps with a tolerance because providers store modification
    /// times at coarser precision than the local file system (Dropbox, SFTP v3 and
    /// WebDAV <c>getlastmodified</c> keep whole seconds, FAT two). A tighter window
    /// makes a just-pushed file look changed again on the next run. Inside the window
    /// a size mismatch still proves a real change, so the raw order picks the
    /// direction (identical times give no direction, so nothing transfers).
    /// </summary>
    private static int CompareModifiedTime(
        DateTime local,
        long localSize,
        DateTime remote,
        long remoteSize)
    {
        var difference = local - remote;

        if (Math.Abs(difference.TotalMilliseconds) < 2000
            && (localSize == remoteSize || difference == TimeSpan.Zero))
            return 0;

        return difference > TimeSpan.Zero ? 1 : -1;
    }

    /// <summary>
    /// Keys a remote listing by the local name of each item. Names Windows cannot use are
    /// stored locally renamed ("a:b" → "a_b"), so keying by that name pairs the two sides on
    /// every run instead of re-pulling, pushing back a twin or deleting the local copy. A local
    /// entry that already has the original name (created before this rule) keeps it. When a
    /// renamed item collides with another remote item, the exact name wins and the renamed one
    /// is reported and skipped. Duplicate exact names still throw, as before.
    /// </summary>
    private Dictionary<string, CloudItemMeta> KeyByLocalName(
        IEnumerable<CloudItemMeta> remoteListing,
        IReadOnlyDictionary<string, FileMetadata> localItems,
        string remoteDir,
        string localDir)
    {
        var items = new Dictionary<string, CloudItemMeta>(StringComparer.OrdinalIgnoreCase);
        var renamed = new List<CloudItemMeta>();
        foreach (var item in remoteListing)
        {
            if (WindowsFileNameHelper.IsValid(item.Name) || localItems.ContainsKey(item.Name))
                items.Add(item.Name, item);
            else
                renamed.Add(item);
        }

        foreach (var item in renamed)
        {
            var localName = WindowsFileNameHelper.Sanitize(item.Name);
            if (!items.TryAdd(localName, item))
                _failures?.Add(new SyncFailure($"{remoteDir}/{item.Name}", SyncFailureOperation.Download,
                    $"'{item.Name}' is not valid on Windows and its replacement name '{localName}' is already used by another remote item.")
                {
                    LocalPath = $"{localDir}/{item.Name}"
                });
        }

        return items;
    }

    /// <summary>
    /// Recursively reconciles one directory level according to the selected sync
    /// mode and checks cancellation before each child is processed.
    /// </summary>
    /// <returns>
    /// On which side this pass changed the directory's direct children. The caller uses it to
    /// give the directory the other side's time once its content is done (see
    /// <see cref="StampDirectoryAsync"/>).
    /// </returns>
    /// <param name="localDirectory">
    /// The local folder's own metadata when known; lets a push re-create the folder when it
    /// turns out to be gone remotely.
    /// </param>
    private async Task<(bool Local, bool Remote)> SyncDirectoryAsync(
        string remoteDir, string localDir, bool isRoot, FileMetadata? localDirectory = null)
    {
        _cancellationToken.ThrowIfCancellationRequested();

        var (unchanged, walkedListing) = await TryWalkUnchangedAsync(remoteDir, localDir);
        if (unchanged is { } done)
            return done;

        // Listing failures on the configured root are hard errors (a removed or
        // inaccessible sync folder is a configuration problem, surfaced via
        // SyncDirectoryMissingException). Below the root they are recorded and the
        // subtree is skipped, so one unreadable folder cannot abort the whole run.
        Dictionary<string, CloudItemMeta> remoteItems;
        Dictionary<string, FileMetadata> localItems;
        try
        {
            // The size pre-scan already listed the remote tree; reuse its snapshot
            // so this directory is not fetched from the provider a second time.
            // A cache miss (e.g. a subtree created remotely mid-run) falls back to
            // a live listing so nothing is skipped.
            var remoteListing = _remoteListings.TryGetValue(remoteDir, out var cachedRemote)
                ? cachedRemote
                : await Guard(SyncEndpoint.Remote,
                    () => ListRemoteWithRetryAsync(remoteDir));

            // An indexed push already listed this folder locally to compare it with the index.
            localItems = (walkedListing ?? await Guard(SyncEndpoint.Local,
                    () => _local.ListAsync(localDir, _user)))
                .ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);

            remoteItems = KeyByLocalName(remoteListing, localItems, remoteDir, localDir);
            NoteRemoteListing(remoteListing);
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SyncDirectoryMissingException missing) when (!isRoot)
        {
            // A push index vouched for this folder, but it is gone remotely: upload it again
            // now instead of silently skipping its new content until the next full scan.
            if (IsRemoteFolderLostUnderIndex(missing, localDirectory))
                return (false, await UploadDirectoryRecursiveAsync(localDir, remoteDir,
                    localDirectory!.ModifiedAt, KnownCreatedAt(localDirectory)));

            // The subfolder was removed after its parent was listed (e.g. deleted
            // while this run walks the tree). Not a failure: the parent already
            // recorded it in the manifest, so the next run reconciles it like any
            // other deletion instead of reporting one error per vanished child.
            return (false, false);
        }
        catch (Exception exception) when (!isRoot)
        {
            _failures?.Add(new SyncFailure(localDir, SyncFailureOperation.List, exception.Message));
            return (false, false);
        }
        _cancellationToken.ThrowIfCancellationRequested();
        await DeleteAbandonedUploadsAsync(localDir);

        // Which side this pass wrote into; adding or removing an entry moves a folder's mtime.
        bool localChanged = false;
        bool remoteChanged = false;

        var allNames = new HashSet<string>(
            remoteItems.Keys.Concat(localItems.Keys),
            StringComparer.OrdinalIgnoreCase);

        foreach (var name in allNames)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            remoteItems.TryGetValue(name, out var remote);
            localItems.TryGetValue(name, out var local);

            if ((local is { IsDirectory: false } && _options.ShouldSkip(local.Name, local.Size))
                || (remote is { IsDirectory: false } && _options.ShouldSkip(remote.Name, remote.Size)))
            {
                _progress.FileDone(Math.Max(local?.Size ?? 0, remote?.Size ?? 0));
                continue;
            }

            // name is the local name; a renamed remote item keeps its original name remotely.
            string remoteChild = $"{remoteDir}/{remote?.Name ?? name}";
            string localChild = $"{localDir}/{name}";

            // The recycle bin and internal Kaimo namespaces are share bookkeeping,
            // not user content. Skipping them keeps a locally recycled file from
            // being re-uploaded (which would otherwise defeat delete propagation).
            if (ShareEntryPolicy.Classify(localChild).Kind != ShareEntryKind.Regular)
                continue;

            if (remote is { IsDirectory: true } && SkipRemoteLoop(remoteChild, localChild))
                continue;

            (bool Local, bool Remote) changed;
            if (local != null && remote == null)
                changed = await ReconcileLocalOnlyAsync(local, localChild, remoteChild);
            else if (local == null && remote != null)
                changed = await ReconcileRemoteOnlyAsync(remote, localChild, remoteChild);
            else if (local!.IsDirectory && remote!.IsDirectory)
                changed = await ReconcileBothDirectoriesAsync(local, remote, localChild, remoteChild);
            else if (local.IsDirectory != remote!.IsDirectory)
                continue;
            else
                changed = await ReconcileBothFilesAsync(local, remote, localChild, remoteChild);

            localChanged |= changed.Local;
            remoteChanged |= changed.Remote;
        }

        return (localChanged, remoteChanged);
    }

    /// <summary>An item that exists only locally.</summary>
    private async Task<(bool Local, bool Remote)> ReconcileLocalOnlyAsync(
        FileMetadata local, string localChild, string remoteChild)
    {
        if (_mode == SyncMode.Pull)
        {
            // Pull mirror: with delete propagation on, the remote is
            // authoritative, so an item present only locally (including one
            // created locally that was never uploaded) is removed to keep the
            // local tree a 1:1 copy of the remote. The delete honors the
            // share recycle bin. Off: local-only items are left untouched.
            if (!_options.SyncDeletions)
                return (false, false);

            _progress.Update(string.Format(SyncProgress.Text("Web_Jobs_CloudSync_Removing", "Removing {0}"), local.Name));
            return (await DeleteLocalAsync(local, localChild), false);
        }

        // Present locally, absent remotely, and known from the last run:
        // it was deleted remotely, so remove it locally instead of
        // re-uploading it. The local delete honors the share recycle bin.
        if (_previousManifest?.Contains(localChild) == true)
        {
            _progress.Update(string.Format(SyncProgress.Text("Web_Jobs_CloudSync_Removing", "Removing {0}"), local.Name));
            return (await DeleteKnownAsync(localChild, () => DeleteLocalAsync(local, localChild)), false);
        }

        if (local.IsDirectory)
        {
            // Creates the remote folder exactly once (SFTP and WebDAV reject a second mkdir) and
            // records it in the manifest only once it exists; otherwise a failed create would let
            // a later run treat the local-only folder as remotely deleted.
            bool created = await UploadDirectoryRecursiveAsync(localChild, remoteChild, local.ModifiedAt, KnownCreatedAt(local));
            return (false, created);
        }

        // A new remote copy: without a known creation time the modification time stands in for it.
        if (await PushFileAsync(localChild, remoteChild, local.Name, local.ModifiedAt,
                KnownCreatedAt(local) ?? local.ModifiedAt, local.Size))
        {
            // Manifest only on success: a file that failed to upload does
            // not exist remotely, so it must not look converged next run.
            RecordPushIndex(localChild, local);
            _recorder?.Created(localChild, false, SyncRunDirection.ToRemote, local.Size, local.ModifiedAt);
            return (false, true);
        }

        return (false, false);
    }

    /// <summary>An item that exists only remotely.</summary>
    private async Task<(bool Local, bool Remote)> ReconcileRemoteOnlyAsync(
        CloudItemMeta remote, string localChild, string remoteChild)
    {
        // Push leaves remote-only items alone, unless it mirrors (deleted after the walk).
        if (_mode == SyncMode.Push)
            return MirrorsToRemote ? QueueRemoteDelete(remote, localChild, remoteChild) : (false, false);

        // Present remotely, absent locally, and known from the last run:
        // it was deleted locally, so remove it remotely instead of
        // re-downloading it.
        if (_previousManifest?.Contains(localChild) == true)
        {
            _progress.Update(string.Format(SyncProgress.Text("Web_Jobs_CloudSync_Removing", "Removing {0}"), remote.Name));
            bool deleted = await DeleteKnownAsync(localChild, () => TryTransferAsync(remoteChild,
                SyncFailureOperation.Delete,
                () => _remote.DeleteAsync(remoteChild, remote.IsDirectory, _cancellationToken),
                localPath: localChild));
            if (deleted)
                _recorder?.Deleted(localChild, remote.IsDirectory, SyncRunDirection.ToRemote, remote.Size, remote.ModifiedAt);
            return (false, deleted);
        }

        if (remote.IsDirectory)
        {
            // Creating the folder would also recreate a parent deleted
            // locally mid-run (see LocalParentExistsAsync); skip it then.
            bool parentGone = false;
            if (await TryTransferAsync(localChild, SyncFailureOperation.CreateDirectory,
                    async () =>
                    {
                        if (!await LocalParentExistsAsync(localChild))
                        {
                            parentGone = true;
                            return;
                        }
                        await _local.CreateDirectoryAsync(localChild, _user);
                    }) && !parentGone)
            {
                _newManifest.Paths.Add(localChild);
                _recorder?.Created(localChild, true, SyncRunDirection.ToLocal, null, remote.ModifiedAt);
                var created = await SyncDirectoryAsync(remoteChild, localChild, isRoot: false);
                // Created by this pass, so the new folder counts as changed locally.
                await StampDirectoryAsync(localChild, remoteChild,
                    (true, created.Remote), local: null, remote);
                return (true, false);
            }
            return (false, false);
        }

        // A new local copy: providers without creation times (smbclient, SFTP) fall back to
        // the modification time, which is the oldest time known for the item.
        if (await PullFileAsync(localChild, remoteChild, remote.Name, remote.ModifiedAt,
                remote.CreatedAt ?? remote.ModifiedAt, remote.Size, listedLocal: null))
        {
            _newManifest.Paths.Add(localChild);
            _recorder?.Created(localChild, false, SyncRunDirection.ToLocal, remote.Size, remote.ModifiedAt);
            return (true, false);
        }

        return (false, false);
    }

    /// <summary>A directory on both sides: recurse, then fix the folder time.</summary>
    private async Task<(bool Local, bool Remote)> ReconcileBothDirectoriesAsync(
        FileMetadata local, CloudItemMeta remote, string localChild, string remoteChild)
    {
        _newManifest.Paths.Add(localChild);
        var changes = await SyncDirectoryAsync(remoteChild, localChild, isRoot: false, local);
        await StampDirectoryAsync(localChild, remoteChild, changes, local, remote);
        return (false, false);
    }

    /// <summary>
    /// A file on both sides: the newer copy wins in the directions the mode allows
    /// (pull: remote → local, push: local → remote, two-way: both).
    /// </summary>
    private async Task<(bool Local, bool Remote)> ReconcileBothFilesAsync(
        FileMetadata local, CloudItemMeta remote, string localChild, string remoteChild)
    {
        // Present on both sides as files: it stays in the converged manifest
        // regardless of whether the newer-copy reconciliation succeeds, because
        // the file still exists on both endpoints either way.
        _newManifest.Paths.Add(localChild);

        int newer = CompareModifiedTime(
            local.ModifiedAt, local.Size, RemoteContentTime(localChild, remote), remote.Size);

        // An overwrite carries the source creation time only when it is earlier than the target's.
        if (newer > 0 && _mode != SyncMode.Pull)
        {
            bool pushed = await PushFileAsync(localChild, remoteChild,
                local.Name, local.ModifiedAt, EarlierCreatedAt(KnownCreatedAt(local), remote.CreatedAt), local.Size);
            // A failed push stays out of the index, so the next run reconciles the file again.
            if (pushed)
            {
                RecordPushIndex(localChild, local);
                _recorder?.Changed(localChild, SyncRunDirection.ToRemote,
                    remote.Size, remote.ModifiedAt, local.Size, local.ModifiedAt);
            }
            return (false, pushed);
        }

        if (newer < 0 && _mode != SyncMode.Push)
        {
            bool pulled = await PullFileAsync(localChild, remoteChild,
                remote.Name, remote.ModifiedAt, EarlierCreatedAt(remote.CreatedAt, KnownCreatedAt(local)), remote.Size, local);
            if (pulled)
            {
                _newManifest.ForgetUploadTime(localChild);
                _recorder?.Changed(localChild, SyncRunDirection.ToLocal,
                    local.Size, local.ModifiedAt, remote.Size, remote.ModifiedAt);
            }
            return (pulled, false);
        }

        // Unchanged (or not allowed in this direction): still progress for the user.
        RecordPushIndex(localChild, local);
        _progress.FileDone(Math.Max(local.Size, remote.Size));
        _progress.Update(SyncProgress.Text("Web_Jobs_CloudSync_Comparing", "Comparing files…"));
        return (false, false);
    }

    /// <summary>
    /// Propagates the deletion of a path known from the last run. A failed delete keeps the path
    /// in the new manifest, so the next run retries it: dropping it would make the surviving copy
    /// look new, and that run would copy the deleted item back.
    /// </summary>
    private async Task<bool> DeleteKnownAsync(string localChild, Func<Task<bool>> delete)
    {
        bool deleted = await delete();
        if (!deleted)
            _newManifest.Paths.Add(localChild);
        return deleted;
    }

    private async Task<bool> DeleteLocalAsync(FileMetadata local, string localChild)
    {
        bool deleted = await TryTransferAsync(localChild, SyncFailureOperation.Delete,
            () => _local.DeleteFileAsync(localChild, _user, _options.HonorRecycleBin));
        if (deleted)
            _recorder?.Deleted(localChild, local.IsDirectory, SyncRunDirection.ToLocal, local.Size, local.ModifiedAt);
        return deleted;
    }

    /// <summary>
    /// Gives a directory the source side's time once its content is synced (post-order, as
    /// <c>rsync -t</c> does): writing children moved the target folder's mtime to "now". Only a
    /// one-sided change has a source; a folder changed on both sides keeps its times. Providers
    /// without folder times (Dropbox) report <see cref="DateTime.MinValue"/> and are skipped.
    /// A folder this pass created (<paramref name="local"/> is <c>null</c>) also gets the remote
    /// creation time, or the modification time when the provider reports none.
    /// Best-effort: a failed stamp never fails the run.
    /// </summary>
    private async Task StampDirectoryAsync(
        string localDir,
        string remoteDir,
        (bool Local, bool Remote) changes,
        FileMetadata? local,
        CloudItemMeta? remote)
    {
        try
        {
            if (changes.Local && !changes.Remote && remote is not null && remote.ModifiedAt > DateTime.MinValue)
                await _local.SetModifiedAtAsync(localDir, _user, remote.ModifiedAt,
                    local is null ? remote.CreatedAt ?? remote.ModifiedAt : null);
            else if (changes.Remote && !changes.Local && local is not null && local.ModifiedAt > DateTime.MinValue)
                await _remote.TrySetDirectoryModifiedTimeAsync(remoteDir, local.ModifiedAt, _cancellationToken);
        }
        catch (Exception) when (!_cancellationToken.IsCancellationRequested)
        {
            // Best-effort: the folder then just keeps the sync time.
        }
    }
}
