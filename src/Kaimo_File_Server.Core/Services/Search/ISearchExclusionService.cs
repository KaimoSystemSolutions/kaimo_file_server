using Kaimo_File_Server.Core.Domain.Identity;

namespace Kaimo_File_Server.Core.Services.Search;

/// <summary>Outcome of changing a search exclusion.</summary>
public enum SearchExclusionResult
{
    Ok,
    /// <summary>Nothing to change (already hidden / not hidden).</summary>
    Unchanged,
    /// <summary>The user reached <see cref="SearchExclusionService.MaxOwnEntries"/>.</summary>
    LimitReached,
    /// <summary>Unknown share or an invalid path.</summary>
    NotFound,
    /// <summary>The actor lacks ManageSearchExclusions for the share.</summary>
    Forbidden,
}

/// <summary>
/// How one file or folder is hidden from the user's search (the Properties dialog toggles).
/// <c>…Via</c> names the folder above that hides it, when the hiding is inherited.
/// </summary>
public sealed record SearchExclusionState(
    bool HiddenForMe, string? HiddenForMeVia,
    bool HiddenForEveryone, string? HiddenForEveryoneVia,
    bool CanManageEveryone)
{
    /// <summary>Hidden for the user by a folder above or by an administrator: the own toggle is locked on.</summary>
    public bool OwnLocked => HiddenForMeVia is not null || HiddenForEveryone || HiddenForEveryoneVia is not null;

    /// <summary>Hidden for everyone by a folder above: the admin toggle is locked on.</summary>
    public bool EveryoneLocked => HiddenForEveryoneVia is not null;
}

/// <summary>
/// Hiding files and folders from search: for oneself, and (with
/// <c>ManagementPermission.ManageSearchExclusions</c> for the share) for everyone. Search only
/// filters; the index stays complete. See <see cref="SearchExclusionSet"/>.
/// </summary>
public interface ISearchExclusionService
{
    Task<SearchExclusionState> GetStateAsync(UserContext user, Guid shareId, string path, CancellationToken ct = default);

    Task<SearchExclusionResult> SetHiddenForMeAsync(
        UserContext user, Guid shareId, string path, bool isDirectory, bool hidden, CancellationToken ct = default);

    Task<SearchExclusionResult> SetHiddenForEveryoneAsync(
        UserContext actor, Guid shareId, string path, bool isDirectory, bool hidden, CancellationToken ct = default);

    /// <summary>The user's own entries with share names.</summary>
    Task<List<SearchExclusionEntry>> ListOwnAsync(UserContext user, CancellationToken ct = default);

    /// <summary>Entries for everyone on shares the actor may manage them for.</summary>
    Task<List<SearchExclusionEntry>> ListForEveryoneAsync(UserContext actor, CancellationToken ct = default);

    /// <summary>Whether the actor holds ManageSearchExclusions anywhere.</summary>
    Task<bool> CanManageAnyAsync(UserContext actor);

    Task<bool> GetHidesRecycleBinAsync(UserContext user, CancellationToken ct = default);

    Task SetHidesRecycleBinAsync(UserContext user, bool hide, CancellationToken ct = default);
}
