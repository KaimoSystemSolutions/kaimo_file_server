using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Repositories.Files;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;

namespace Kaimo_File_Server.Core.Services.Search;

/// <inheritdoc />
public sealed class SearchExclusionService(
    ISearchExclusionRepository repository,
    IShareRepository shares,
    IManagementAuthService auth) : ISearchExclusionService
{
    /// <summary>Own entries per user; keeps every search's filter small.</summary>
    public const int MaxOwnEntries = 500;

    private const ManagementPermission Permission = ManagementPermission.ManageSearchExclusions;

    public async Task<SearchExclusionState> GetStateAsync(
        UserContext user, Guid shareId, string path, CancellationToken ct = default)
    {
        var normalized = ShareRelativePath.Normalize(path);
        var covering = await repository.ListCoveringAsync(user.User.Id, shareId, normalized, ct);
        var own = covering.Where(e => !e.IsForEveryone).ToList();
        var everyone = covering.Where(e => e.IsForEveryone).ToList();

        return new SearchExclusionState(
            HiddenForMe: own.Any(e => e.Path == normalized),
            HiddenForMeVia: Closest(own, normalized),
            HiddenForEveryone: everyone.Any(e => e.Path == normalized),
            HiddenForEveryoneVia: Closest(everyone, normalized),
            CanManageEveryone: await auth.CanManageShareAsync(user, shareId, Permission));
    }

    public async Task<SearchExclusionResult> SetHiddenForMeAsync(
        UserContext user, Guid shareId, string path, bool isDirectory, bool hidden, CancellationToken ct = default)
    {
        if (await ResolveAsync(shareId, path) is not { } normalized)
            return SearchExclusionResult.NotFound;

        var userId = user.User.Id;
        if (!hidden)
            return await repository.RemoveAsync(shareId, normalized, userId, ct)
                ? SearchExclusionResult.Ok : SearchExclusionResult.Unchanged;

        if (await repository.CountOwnAsync(userId, ct) >= MaxOwnEntries)
            return SearchExclusionResult.LimitReached;
        return await repository.AddAsync(Entry(shareId, normalized, isDirectory, userId, userId), ct)
            ? SearchExclusionResult.Ok : SearchExclusionResult.Unchanged;
    }

    public async Task<SearchExclusionResult> SetHiddenForEveryoneAsync(
        UserContext actor, Guid shareId, string path, bool isDirectory, bool hidden, CancellationToken ct = default)
    {
        if (await ResolveAsync(shareId, path) is not { } normalized)
            return SearchExclusionResult.NotFound;
        if (!await auth.CanManageShareAsync(actor, shareId, Permission))
            return SearchExclusionResult.Forbidden;

        var changed = hidden
            ? await repository.AddAsync(Entry(shareId, normalized, isDirectory, null, actor.User.Id), ct)
            : await repository.RemoveAsync(shareId, normalized, null, ct);
        return changed ? SearchExclusionResult.Ok : SearchExclusionResult.Unchanged;
    }

    public async Task<List<SearchExclusionEntry>> ListOwnAsync(UserContext user, CancellationToken ct = default)
        => await WithShareNamesAsync(await repository.ListOwnAsync(user.User.Id, ct));

    public async Task<List<SearchExclusionEntry>> ListForEveryoneAsync(UserContext actor, CancellationToken ct = default)
    {
        var scope = await auth.GetAuthorizedShareIdsAsync(actor, Permission);
        var entries = await repository.ListForEveryoneAsync(ct);
        if (!scope.IsUnrestricted)
            entries = entries.Where(e => scope.ScopeIds.Contains(e.ShareId)).ToList();
        return await WithShareNamesAsync(entries);
    }

    public Task<bool> CanManageAnyAsync(UserContext actor) => auth.HasAnyPermissionAsync(actor, Permission);

    public Task<bool> GetHidesRecycleBinAsync(UserContext user, CancellationToken ct = default)
        => repository.GetHidesRecycleBinAsync(user.User.Id, ct);

    public Task SetHidesRecycleBinAsync(UserContext user, bool hide, CancellationToken ct = default)
        => repository.SetHidesRecycleBinAsync(user.User.Id, hide, ct);

    /// <summary>The normalized path in an existing share, or null (traversal, control characters, unknown share).</summary>
    private async Task<string?> ResolveAsync(Guid shareId, string path)
    {
        if (!ShareRelativePath.TryNormalizeStrict((path ?? string.Empty).Replace('\\', '/').Trim('/'), out var normalized))
            return null;
        return await shares.GetByIdAsync(shareId) is null ? null : normalized;
    }

    /// <summary>The nearest folder above <paramref name="path"/> among <paramref name="entries"/>, if any.</summary>
    private static string? Closest(List<SearchExclusion> entries, string path)
        => entries.Where(e => e.Path != path).OrderByDescending(e => e.Path.Length).Select(e => e.Path).FirstOrDefault();

    private async Task<List<SearchExclusionEntry>> WithShareNamesAsync(List<SearchExclusion> entries)
    {
        if (entries.Count == 0)
            return [];
        var names = (await shares.GetAllAsync()).ToDictionary(s => s.Id, s => s.Name);
        return entries
            .Where(e => names.ContainsKey(e.ShareId))
            .Select(e => new SearchExclusionEntry(e.Id, e.ShareId, names[e.ShareId], e.Path, e.IsDirectory, e.IsForEveryone))
            .OrderBy(e => e.ShareName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static SearchExclusion Entry(Guid shareId, string path, bool isDirectory, Guid? userId, Guid createdBy)
        => new() { ShareId = shareId, Path = path, IsDirectory = isDirectory, UserId = userId, CreatedByUserId = createdBy };
}
