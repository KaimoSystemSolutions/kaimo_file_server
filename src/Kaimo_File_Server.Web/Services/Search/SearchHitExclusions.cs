using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Infrastructure.Services.Files;
using Kaimo_File_Server.Search;
using Kaimo_File_Server.Web.Components.Search;
using Microsoft.AspNetCore.Components.Authorization;

namespace Kaimo_File_Server.Web.Services.Search;

/// <summary>
/// "Exclude from search" for a hit as the web shows it: maps the hit back to its share and
/// share-relative path (the own home is shown as "user" relative to the home folder) and hides it
/// for the signed-in user.
/// </summary>
public sealed class SearchHitExclusions(
    AuthenticationStateProvider authState,
    IUserContextFactory users,
    IShareRepository shares,
    ISearchExclusionService exclusions)
{
    public async Task<SearchExclusionResult> HideForMeAsync(SearchExcludeTarget target)
    {
        var user = await ActorAsync();
        if (user is null)
            return SearchExclusionResult.Forbidden;

        var (shareName, path) = ToServerLocation(target, user.User.Id);
        var share = await shares.GetByNameAsync(shareName);
        return share is null
            ? SearchExclusionResult.NotFound
            : await exclusions.SetHiddenForMeAsync(user, share.Id, path, target.IsDirectory, true);
    }

    /// <summary>The reverse of <see cref="SearchHitNavigation.ToWebHit"/>: share name and share-relative path.</summary>
    internal static (string ShareName, string Path) ToServerLocation(SearchExcludeTarget target, Guid userId)
    {
        var path = ShareRelativePath.Normalize(target.Path);
        return target.Share == SearchHitNavigation.HomeRoute
            ? (HomeDirectoryService.ShareName, ShareRelativePath.Combine(HomeDirectoryService.HomePathOf(userId), path))
            : (target.Share, path);
    }

    private async Task<UserContext?> ActorAsync()
    {
        var username = (await authState.GetAuthenticationStateAsync()).User.Identity?.Name;
        return string.IsNullOrEmpty(username) ? null : await users.CreateByUsernameAsync(username);
    }
}
