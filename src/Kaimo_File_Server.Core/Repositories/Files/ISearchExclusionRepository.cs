using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Services.Search;

namespace Kaimo_File_Server.Core.Repositories.Files;

/// <summary>
/// Persistence of <see cref="SearchExclusion"/> entries and the per-user recycle-bin flag. Paths are
/// share-relative and normalized; a path covers itself and everything below it.
/// </summary>
public interface ISearchExclusionRepository
{
    /// <summary>What the user's search hides: own entries, entries for everyone, the recycle-bin flag.</summary>
    Task<SearchExclusionSet> GetSetForUserAsync(Guid userId, CancellationToken ct = default);

    Task<List<SearchExclusion>> ListOwnAsync(Guid userId, CancellationToken ct = default);

    Task<List<SearchExclusion>> ListForEveryoneAsync(CancellationToken ct = default);

    /// <summary>The user's and everyone's entries on <paramref name="path"/> or any folder above it.</summary>
    Task<List<SearchExclusion>> ListCoveringAsync(Guid userId, Guid shareId, string path, CancellationToken ct = default);

    Task<int> CountOwnAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Stores the entry; false when the same owner already hides that path.</summary>
    Task<bool> AddAsync(SearchExclusion entry, CancellationToken ct = default);

    /// <summary>Removes the owner's entry on exactly that path (<paramref name="userId"/> null = everyone's).</summary>
    Task<bool> RemoveAsync(Guid shareId, string path, Guid? userId, CancellationToken ct = default);

    /// <summary>Rebases entries on <paramref name="oldPath"/> and below after a rename or move.</summary>
    Task RenamePathAsync(Guid shareId, string oldPath, string newPath);

    /// <summary>Drops entries on <paramref name="path"/> and below after a permanent delete.</summary>
    Task DeletePathAsync(Guid shareId, string path);

    Task<bool> GetHidesRecycleBinAsync(Guid userId, CancellationToken ct = default);

    Task SetHidesRecycleBinAsync(Guid userId, bool hide, CancellationToken ct = default);
}
