using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Services.Search;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;

namespace Kaimo_File_Server.Web.Controllers.Api;

/// <summary>
/// The caller's own search exclusions ("hide from my search"), the same store the web UI edits, so
/// what is hidden in the web is hidden in the apps and the other way round. Paths travel in JSON
/// bodies, never in the URL. Entries for everyone are managed in the web only.
/// </summary>
[Authorize]
[Route("api/v1/search/exclusions")]
[EnableRateLimiting(SearchApiController.RateLimitPolicy)]
public sealed class SearchExclusionsApiController(
    IUserContextFactory userContextFactory,
    ISearchExclusionService exclusions) : ApiControllerBase
{
    /// <summary>Lists the caller's own hidden files and folders and whether recycle bins are hidden.</summary>
    [HttpGet]
    public async Task<IActionResult> List()
    {
        var user = await ResolveUserAsync(userContextFactory);
        if (user is null) return ApiUnauthorized();

        Response.Headers[HeaderNames.CacheControl] = "no-store";
        var ct = HttpContext.RequestAborted;
        var items = (await exclusions.ListOwnAsync(user, ct))
            .Select(e => new SearchExclusionDto(e.ShareId, e.ShareName, e.Path, e.IsDirectory))
            .ToList();
        return Ok(new SearchExclusionsDto(await exclusions.GetHidesRecycleBinAsync(user, ct), items));
    }

    /// <summary>Hides a file or folder from the caller's search, or shows it again.</summary>
    [HttpPost]
    public async Task<IActionResult> Set([FromBody] SetSearchExclusionDto? request)
    {
        var user = await ResolveUserAsync(userContextFactory);
        if (user is null) return ApiUnauthorized();
        if (request is null)
            return ApiBadRequest("invalid_request", "A body with 'shareId', 'path' and 'hidden' is required.");

        var result = await exclusions.SetHiddenForMeAsync(
            user, request.ShareId, request.Path ?? string.Empty, request.IsDirectory, request.Hidden,
            HttpContext.RequestAborted);
        return result switch
        {
            SearchExclusionResult.Ok or SearchExclusionResult.Unchanged => NoContent(),
            SearchExclusionResult.LimitReached => Conflict(new ApiError("limit_reached",
                $"At most {SearchExclusionService.MaxOwnEntries} items can be hidden.")),
            _ => ApiNotFound("Share or path not found.")
        };
    }

    /// <summary>Keeps recycle-bin contents out of the caller's search (default) or lets them in.</summary>
    [HttpPut("recycle-bin")]
    public async Task<IActionResult> SetRecycleBin([FromBody] SetSearchRecycleBinDto? request)
    {
        var user = await ResolveUserAsync(userContextFactory);
        if (user is null) return ApiUnauthorized();
        if (request is null)
            return ApiBadRequest("invalid_request", "A body with 'hide' is required.");

        await exclusions.SetHidesRecycleBinAsync(user, request.Hide, HttpContext.RequestAborted);
        return NoContent();
    }
}
