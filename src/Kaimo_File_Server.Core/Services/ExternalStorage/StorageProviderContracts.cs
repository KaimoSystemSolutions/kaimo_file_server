using Kaimo_File_Server.Core.Domain;

namespace Kaimo_File_Server.Core.Services.ExternalStorage;

/// <summary>
/// Provider-neutral boundary for selecting and validating durable remote roots.
/// Consumers do not need to know whether a provider identifies directories by
/// path, share/export name, or a stable provider item ID.
/// </summary>
public interface IStorageDirectoryTargetResolver
{
    Task<IReadOnlyList<RemoteStorageItem>> ListDirectoriesAsync(
        StorageConnection connection,
        string path,
        CancellationToken cancellationToken = default);

    Task<StorageDirectoryTarget> ResolveDirectoryAsync(
        StorageConnection connection,
        string path,
        CancellationToken cancellationToken = default);
}

/// <summary>Optional file-store operations exposed by browse-capable providers.</summary>
public interface IRemoteFileStore
{
    Task<IReadOnlyList<RemoteStorageItem>> ListAsync(
        string path,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Optional: one file, with the same size and time <see cref="ListAsync"/> reports for it. Only
    /// needed where the server may ignore <see cref="TrySetTimesAsync"/>. <c>null</c> = not supported
    /// (the default) or no such file.
    /// </summary>
    Task<RemoteStorageItem?> TryGetFileAsync(string path, CancellationToken cancellationToken = default)
        => Task.FromResult<RemoteStorageItem?>(null);

    /// <summary>How many <see cref="ListAsync"/> calls a sync may run at once (default: one).</summary>
    int ListConcurrency => 1;

    /// <summary>
    /// Optional: lists every folder below <paramref name="path"/> in one call, keyed by the folder
    /// path relative to it ("" = the folder itself, "a/b" = nested). Leave out any folder that could
    /// not be listed completely. <c>null</c> = not supported (the default).
    /// </summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<RemoteStorageItem>>?> TryListTreeAsync(
        string path,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<RemoteStorageItem>>?>(null);

    Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// Copies a remote file into <paramref name="target"/>. Providers whose
    /// <see cref="OpenReadAsync"/> spools to a temporary file override this to stream instead,
    /// so a large file does not have to fit into the temporary directory.
    /// </summary>
    async Task DownloadToAsync(string path, Stream target, CancellationToken cancellationToken = default)
    {
        await using Stream source = await OpenReadAsync(path, cancellationToken);
        await source.CopyToAsync(target, cancellationToken);
    }

    Task WriteAsync(
        string path,
        Stream content,
        bool overwrite,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Same, with the source modification time (if known) for servers that only take it together
    /// with the content. Best-effort: other providers ignore it, so callers still use
    /// <see cref="TrySetTimesAsync"/> afterwards.
    /// </summary>
    Task WriteAsync(
        string path,
        Stream content,
        bool overwrite,
        DateTime? modifiedUtc,
        CancellationToken cancellationToken = default)
        => WriteAsync(path, content, overwrite, cancellationToken);

    Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default);
    Task DeleteAsync(string path, bool recursive, CancellationToken cancellationToken = default);
    Task MoveAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Best-effort: stamps a file's modification time after a write so a sync keeps the
    /// source mtime. Providers that cannot set it keep this no-op default; the next sync
    /// then sees the upload time instead.
    /// </summary>
    Task TrySetModifiedTimeAsync(string path, DateTime modifiedUtc, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>
    /// Same for a directory, once a sync wrote its content. Defaults to the file variant;
    /// providers that address directories differently (WebDAV collections) override it.
    /// </summary>
    Task TrySetDirectoryModifiedTimeAsync(string path, DateTime modifiedUtc, CancellationToken cancellationToken = default)
        => TrySetModifiedTimeAsync(path, modifiedUtc, cancellationToken);

    /// <summary>
    /// Best-effort: stamps the modification time and, when <paramref name="createdUtc"/> is set,
    /// the creation time. Providers without settable creation times keep this default.
    /// </summary>
    Task TrySetTimesAsync(
        string path, DateTime modifiedUtc, DateTime? createdUtc, CancellationToken cancellationToken = default)
        => TrySetModifiedTimeAsync(path, modifiedUtc, cancellationToken);

    /// <summary>Directory variant of <see cref="TrySetTimesAsync"/>.</summary>
    Task TrySetDirectoryTimesAsync(
        string path, DateTime modifiedUtc, DateTime? createdUtc, CancellationToken cancellationToken = default)
        => TrySetDirectoryModifiedTimeAsync(path, modifiedUtc, cancellationToken);
}

/// <summary>Optional native sync transport, for example rsync over pinned SSH.</summary>
public interface IOptimizedStorageSync
{
    /// <summary>
    /// Runs the native transfer and returns the absolute filesystem paths of the
    /// regular files that were newly written into the local tree (pull only) so
    /// the caller can hand exactly those to the search index without a full-share
    /// rescan. A push, or a transport that cannot itemize its changes, returns an
    /// empty list.
    /// </summary>
    Task<IReadOnlyList<string>> SynchronizeAsync(
        OptimizedSyncRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the child folders of <paramref name="path"/> so an administrator can pick a sync
    /// folder. This is no item-level file contract: the provider stays sync-only.
    /// Throws <see cref="RemoteFolderNotSyncableException"/> when the transport may not read the folder.
    /// </summary>
    Task<IReadOnlyList<RemoteStorageItem>> ListDirectoriesAsync(
        string path,
        CancellationToken cancellationToken = default);
}

/// <summary>A live provider session exposes only operations declared by its capabilities.</summary>
public interface IStorageSession : IAsyncDisposable
{
    Guid ConnectionId { get; }
    StorageProviderCapabilities Capabilities { get; }
    IRemoteFileStore? RemoteFiles { get; }
    IOptimizedStorageSync? OptimizedSync { get; }
}

/// <summary>
/// Lifecycle boundary implemented once per provider. Generic UI and runtime
/// code resolve providers by ID and never branch on provider-specific names.
/// </summary>
public interface IStorageConnectionProvider
{
    string Id { get; }
    string DisplayName { get; }
    StorageProviderCapabilities Capabilities { get; }
    IReadOnlySet<StorageAuthorizationMode> AuthorizationModes { get; }

    Task<IStorageSession> OpenSessionAsync(
        StorageConnection connection,
        CancellationToken cancellationToken = default);

    Task<StorageConnectionHealthResult> TestAsync(
        StorageConnection connection,
        CancellationToken cancellationToken = default);

    Task RevokeAsync(
        StorageConnection connection,
        CancellationToken cancellationToken = default);
}

public interface IStorageConnectionProviderCatalog
{
    IReadOnlyCollection<IStorageConnectionProvider> Providers { get; }
    bool TryGet(string providerId, out IStorageConnectionProvider provider);
    IStorageConnectionProvider GetRequired(string providerId);
}
