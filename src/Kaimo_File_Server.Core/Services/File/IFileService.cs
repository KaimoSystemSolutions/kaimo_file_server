using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Services.Versioning;
using Kaimo_File_Server.Core.Storage;

namespace Kaimo_File_Server.Core.Services.File
{
    /// <summary>
    /// Central abstraction for all file operations with permission checks.
    /// 
    /// Every transport (SMB, HTTP, NFS) depends on this interface, not the concrete class.
    /// This enables:
    ///   - Unit testing with mocked file operations
    ///   - Alternative implementations (e.g. cloud storage backend)
    ///   - Decorator pattern for cross-cutting concerns (logging, caching, auditing)
    /// </summary>
    public interface IFileService
    {
        // ------------ Permission Checks ------------
        Task<bool> CanReadAsync(string path, UserContext user);
        Task<bool> CanWriteAsync(string path, UserContext user);
        Task<bool> CanCreateAsync(string path, UserContext user);
        Task<bool> CanDeleteAsync(string path, UserContext user);
        Task<bool> CanListAsync(string path, UserContext user);

        // ------------ Full Operations ------------
        string ToAbsolutePath(string path);
        Task<Stream> ReadFileAsync(string path, UserContext user);
        // Same as above; with preserveAccessTime the read does not count as an access (the file's
        // last-access time is restored on dispose). Used by sync transfers.
        Task<Stream> ReadFileAsync(string path, UserContext user, bool preserveAccessTime);
        
        
        // expects a local path inside the share. so if the storage path was
        // /storage/general/folder/file.txt
        // it would expect folder/file.txt
        Task WriteFileAsync(string path, Stream data, UserContext user, CancellationToken cancellationToken = default);
        // Same as above, but stamps the source modification time (e.g. from a sync client) on the
        // written file before the change-log entry is recorded; null keeps the write time.
        Task WriteFileAsync(string path, Stream data, UserContext user, DateTime? modifiedAtUtc, CancellationToken cancellationToken = default);
        // Same as above, plus a source creation time: always kept on a new file, adopted by an
        // overwrite only when it is older (the item existed earlier on the other side).
        // Implementations without creation-time support fall back to the overload above.
        Task WriteFileAsync(string path, Stream data, UserContext user, DateTime? modifiedAtUtc, DateTime? createdAtUtc, CancellationToken cancellationToken = default)
            => WriteFileAsync(path, data, user, modifiedAtUtc, cancellationToken);
        // Same as above with all three source times (null = unknown). Created only ever moves back,
        // Modified and Accessed only move forward on an overwrite; without an access time the file
        // gets its stamped modification time as last access (see docu/external-access/rest-api.md).
        Task WriteFileAsync(string path, Stream data, UserContext user, FileTimes sourceTimes, CancellationToken cancellationToken = default)
            => WriteFileAsync(path, data, user, sourceTimes.LastWritten, sourceTimes.Created, cancellationToken);
        // Creates or atomically replaces a file with content pushed by writeContent, which must not
        // dispose the stream. If it throws, an existing file stays unchanged and a new one never
        // appears. Takes no version snapshot: for writers whose source of truth lives elsewhere
        // (sync pulls), where a local version would only duplicate the remote copy on disk.
        Task ReplaceFileAsync(string path, Func<Stream, CancellationToken, Task> writeContent, UserContext user, FileTimes sourceTimes, CancellationToken cancellationToken = default);
        // Removes temporary upload files that a crashed process left directly in this folder.
        Task DeleteAbandonedUploadsAsync(string directoryPath, UserContext user) => Task.CompletedTask;
        Task CreateFileAsync(string path, UserContext user);
        Task CreateDirectoryAsync(string path, UserContext user);
        Task DeleteFileAsync(string path, UserContext user, bool isRecycleEnabled);
        // Same as above, but returns the share-relative path the item landed at in the recycle
        // bin (including a collision suffix), or null when it was deleted permanently. The web
        // file browser uses it to undo a delete. Implementations without a recycle bin report null.
        async Task<string?> DeleteFileReturningRecyclePathAsync(string path, UserContext user, bool isRecycleEnabled)
        {
            await DeleteFileAsync(path, user, isRecycleEnabled);
            return null;
        }
        Task<FileMetadata> GetMetadataAsync(string path, UserContext user);
        Task<List<FileMetadata>> ListAsync(string directoryPath, UserContext user);

        /// <summary>
        /// The item as the parent listing shows it, or null when it is missing, hidden or not
        /// readable for <paramref name="user"/> (a parent the user may not list throws, like
        /// <see cref="ListAsync"/>). The share root ("") is its own metadata. Implementations
        /// should answer without listing the parent; this default does exactly that lookup.
        /// </summary>
        async Task<FileMetadata?> FindEntryAsync(string path, UserContext user)
        {
            if (path.Length == 0)
                return await GetMetadataAsync(string.Empty, user);

            var name = ShareRelativePath.GetFileName(path);
            try
            {
                return (await ListAsync(ShareRelativePath.GetParent(path), user))
                    .FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
                return null; // the parent itself is missing
            }
        }
        /// <summary>
        /// Sync only: whether an entry exists at <paramref name="path"/> at all, including one
        /// that <see cref="ListAsync"/> hides from <paramref name="user"/> because of permissions.
        /// Lets a mirroring push tell an entry it may not see from one that was deleted, so it
        /// never deletes the remote copy of the former. Not an authorization check: its result
        /// must never be shown to a user. Implementations without permissions use this default.
        /// </summary>
        async Task<bool> EntryExistsForSyncAsync(string path, UserContext user)
        {
            try
            {
                return await FindEntryAsync(path, user) is not null;
            }
            catch (UnauthorizedAccessException)
            {
                return true; // the parent may not be listed: whatever is there must be kept
            }
        }

        Task RenameAsync(string oldPath, string newPath, UserContext user);
        Task<long> GetDirectorySizeAsync(string relativePath, UserContext userContext);
        Task UnzipAsync(string zipPath, string targetPath, UserContext user);
        Task ArchiveAsync(List<string> sourcePaths, string targetPath, string format, UserContext user);

        Task SetModifiedAtAsync(string path, UserContext user, DateTime time);
        // Stamps a modification and/or creation time (null = leave unchanged) on an existing item.
        Task SetModifiedAtAsync(string path, UserContext user, DateTime? modifiedAtUtc, DateTime? createdAtUtc)
            => modifiedAtUtc is { } time ? SetModifiedAtAsync(path, user, time) : Task.CompletedTask;
        // Same as above, plus the last-access time, applied after the modification time.
        Task SetTimesAsync(string path, UserContext user, FileTimes times)
            => SetModifiedAtAsync(path, user, times.LastWritten, times.Created);
        // ------------ Hooks ------------

        Task OnFileCreated(string absolutePath, Task<Stream> fileData);
        
        Task onDirectoryCreated(string absolutePath);

        Task onFileDeleted(string absolutePath);

        Task onDirectoryDeleted(string absolutePath);

        // ---- External-writer close hooks (Samba VFS direct I/O) ----
        // Samba performs the raw I/O natively, then calls these so the same
        // cross-cutting effects as FileSession.DisposeAsync run: versioning,
        // search indexing, ownership. Failures reach the bridge so the durable
        // event remains unacknowledged and is retried.

        /// <summary>
        /// A file was written+closed externally: snapshot a version, index it,
        /// and stamp its owner from the immutable content captured from the
        /// exact closing handle.
        /// </summary>
        Task NotifyExternalCloseAsync(
            string path,
            UserContext user,
            Func<Task<Stream>> openCapturedContent);

        /// <summary>A directory was created externally: index it and stamp owner.</summary>
        Task NotifyExternalMkdirAsync(string path, UserContext user);

        /// <summary>A file/directory was deleted externally: remove it from the search index.</summary>
        Task NotifyExternalDeleteAsync(string path, bool isDirectory);

        /// <summary>A file/directory was renamed externally: realign ACL records and the search index.</summary>
        Task NotifyExternalRenameAsync(
            string oldPath,
            string newPath,
            bool isDirectory,
            Guid sambaLifecycleEventId);

        /// <summary>
        /// Returns the subset of paths the user has ListReadData permission on.
        /// Single DB round trip via batch ACL evaluation.
        ///
        /// Used by SMB QueryDirectory to filter listings without N+1 queries.
        /// </summary>
        Task<HashSet<string>> FilterReadablePathsAsync(
            IReadOnlyList<(string relativePath, bool isDirectory)> items,
            UserContext user);

        Task<FileOpenResult> OpenAsync(
            string path,
            OpenMode mode,
            AccessIntent intent,
            ShareIntent share,
            UserContext user,
            CancellationToken ct = default);

        Task<IFileSession> OpenSnapshotAsync(
            string realPath,
            DateTime snapshotTimestampUtc,
            UserContext user,
            CancellationToken ct = default);

        Task<List<DateTime>> GetSnapshotTimestampsAsync(UserContext user);

        // ------------ Versioning (web UI) ------------

        /// <summary>
        /// Lists all stored versions of a file (newest first). Requires read access.
        /// Returns an empty list when versioning is not configured.
        /// </summary>
        Task<List<FileVersion>> GetFileVersionsAsync(string path, UserContext user);

        /// <summary>
        /// Reads the content of a specific version of a file. Requires read access.
        /// The returned stream is seekable; large versions may be backed by a
        /// delete-on-close temporary file instead of managed memory.
        /// </summary>
        Task<Stream> ReadFileVersionAsync(string path, DateTime snapshotTimestampUtc, UserContext user);

        /// <summary>
        /// Restores a file to the content of an earlier version. The current content
        /// is snapshotted as its own version first, so a restore is itself undoable.
        /// Throws <see cref="VersionBackupUnavailableException"/> without touching the file
        /// when that snapshot cannot be stored (policy, low space). Requires write access.
        /// </summary>
        Task RestoreFileVersionAsync(string path, DateTime snapshotTimestampUtc, UserContext user);

        /// <summary>
        /// As <see cref="RestoreFileVersionAsync(string, DateTime, UserContext)"/>; with
        /// <paramref name="allowWithoutBackup"/> the restore proceeds even when the current
        /// content cannot be preserved (the user confirmed losing it).
        /// </summary>
        Task RestoreFileVersionAsync(
            string path, DateTime snapshotTimestampUtc, UserContext user, bool allowWithoutBackup)
            => RestoreFileVersionAsync(path, snapshotTimestampUtc, user);

        /// <summary>
        /// Distinct snapshot timestamps of any file inside a folder (newest first).
        /// Drives the "point-in-time" picker in the web UI. Requires list access.
        /// </summary>
        Task<List<DateTime>> GetFolderSnapshotTimestampsAsync(string folderPath, UserContext user);

        /// <summary>
        /// As <see cref="GetFolderSnapshotTimestampsAsync(string, UserContext)"/>, but only the
        /// newest <paramref name="limit"/> timestamps, cut off in the database.
        /// </summary>
        async Task<List<DateTime>> GetFolderSnapshotTimestampsAsync(string folderPath, UserContext user, int limit)
            => (await GetFolderSnapshotTimestampsAsync(folderPath, user)).Take(limit).ToList();

        /// <summary>
        /// Point-in-time state of a folder: for every versioned file the user may
        /// read, the newest version at or before <paramref name="asOfUtc"/>.
        /// Requires list access on the folder.
        /// </summary>
        Task<List<FileVersion>> GetFolderSnapshotAsync(string folderPath, DateTime asOfUtc, UserContext user);

        Task<List<FileVersion>> GetFolderSnapshotAsync(
            string folderPath, DateTime asOfUtc, UserContext user,
            CancellationToken cancellationToken) =>
            GetFolderSnapshotAsync(folderPath, asOfUtc, user)
                .WaitAsync(cancellationToken);
    }
}
