using System.Security.Claims;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Web.Controllers.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Controllers.Api;

/// <summary>The client apps read and change the caller's own search exclusions (same store as the web).</summary>
public sealed class SearchExclusionsApiTests
{
    private static readonly UserContext Caller = new(new User(Guid.NewGuid(), "Anna", "anna", "h", "nt"), [], [], []);
    private readonly Mock<ISearchExclusionService> _service = new();

    private SearchExclusionsApiController Controller()
    {
        var users = new Mock<IUserContextFactory>();
        users.Setup(f => f.CreateByUserIdAsync(Caller.User.Id)).ReturnsAsync(Caller);
        return new SearchExclusionsApiController(users.Object, _service.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, Caller.User.Id.ToString())], "test"))
                }
            }
        };
    }

    [Fact]
    public async Task List_returns_own_entries_and_the_recycle_bin_flag()
    {
        var share = Guid.NewGuid();
        _service.Setup(s => s.ListOwnAsync(Caller, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SearchExclusionEntry(Guid.NewGuid(), share, "Team", "old", true, false)]);
        _service.Setup(s => s.GetHidesRecycleBinAsync(Caller, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var result = await Controller().List();

        var dto = Assert.IsType<SearchExclusionsDto>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.False(dto.HidesRecycleBin);
        var item = Assert.Single(dto.Items);
        Assert.Equal((share, "Team", "old", true), (item.ShareId, item.ShareName, item.Path, item.IsDirectory));
    }

    [Theory]
    [InlineData(SearchExclusionResult.Ok, 204)]
    [InlineData(SearchExclusionResult.Unchanged, 204)]
    [InlineData(SearchExclusionResult.NotFound, 404)]
    [InlineData(SearchExclusionResult.LimitReached, 409)]
    public async Task Set_hides_or_shows_for_the_caller(SearchExclusionResult outcome, int status)
    {
        var share = Guid.NewGuid();
        _service.Setup(s => s.SetHiddenForMeAsync(Caller, share, "a/b", false, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(outcome);

        var result = await Controller().Set(new SetSearchExclusionDto(share, "a/b", IsDirectory: false, Hidden: true));

        Assert.Equal(status, Assert.IsAssignableFrom<IStatusCodeActionResult>(result).StatusCode);
    }

    [Fact]
    public async Task Set_without_a_body_is_rejected()
        => Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeActionResult>(await Controller().Set(null)).StatusCode);

    [Fact]
    public async Task Recycle_bin_flag_is_stored_for_the_caller()
    {
        var result = await Controller().SetRecycleBin(new SetSearchRecycleBinDto(Hide: false));

        Assert.Equal(204, Assert.IsAssignableFrom<IStatusCodeActionResult>(result).StatusCode);
        _service.Verify(s => s.SetHidesRecycleBinAsync(Caller, false, It.IsAny<CancellationToken>()), Times.Once);
    }
}
