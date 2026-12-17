using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Search;

namespace Kaimo_File_Server.Core.Services.Search;

public interface ISearchService
{
    Task onFileCreated(string absolutePath, Task<Stream> fileData, CancellationToken ct = default);
    Task onFileDeleted(string absolutePath);

    Task onDirectoryCreated(string absolutePath);
    Task onDirectoryDeleted(string absolutePath);

    /// <summary>
    /// Updates the index after a file has been renamed/moved. The stable id of a
    /// document is derived from its absolute path, so the document is re-indexed
    /// under the new id and the old entry is removed.
    /// </summary>
    Task onFileRenamed(string oldAbsolutePath, string newAbsolutePath);

    /// <summary>
    /// Updates the index after a directory has been renamed/moved. Every indexed
    /// document below the old path gets its paths/id rewritten to the new location.
    /// </summary>
    Task onDirectoryRenamed(string oldAbsolutePath, string newAbsolutePath);

    /// <summary>
    /// Searches the index and returns ONLY the documents the given user is allowed
    /// to read (ListReadData). The ACL check is mandatory and performed before any
    /// result leaves the service — never expose raw hits to the UI.
    ///
    /// Optionally scoped: when <paramref name="shareName"/> is set, only hits in that
    /// share are considered; when <paramref name="pathPrefix"/> is also set (a
    /// share-relative folder path), only that folder and everything below it. Both
    /// null (the default) keeps the original global-across-all-shares behavior.
    ///
    /// Hidden items are left out unless <paramref name="includeHidden"/> is set ("Show hidden"): the
    /// user's own and everyone's search exclusions, and recycle-bin contents (indexed, hidden unless
    /// the user opted out). A scope inside a recycle bin or a hidden folder shows its contents.
    /// With <paramref name="includeHidden"/> the hits carry <see cref="FileDocument.HiddenReason"/>.
    ///
    /// <paramref name="maxHits"/> is the number of readable hits collected before paging stops
    /// (null = the backend default of 50; capped by the raw scan limit). A result of at least
    /// that size may be incomplete.
    /// </summary>
    Task<List<FileDocument>> SearchAsync(
        string searchText, UserContext user,
        string? shareName = null, string? pathPrefix = null,
        CancellationToken ct = default, bool includeHidden = false, int? maxHits = null);

    Task InitializeAsync(CancellationToken ct = default);
}
