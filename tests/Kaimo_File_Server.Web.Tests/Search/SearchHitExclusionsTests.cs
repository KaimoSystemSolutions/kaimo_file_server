using System.Security.Claims;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Search;
using Kaimo_File_Server.Web.Components.Search;
using Kaimo_File_Server.Web.Services.Search;
using Microsoft.AspNetCore.Components.Authorization;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Search;

/// <summary>"Exclude from search" on a hit as the web shows it (the own home as "user").</summary>
public sealed class SearchHitExclusionsTests
{
    private static readonly User Anna = new(Guid.NewGuid(), "Anna", "anna", "h", "nt");
    private static readonly UserContext Caller = new(Anna, [], [], []);
    private static readonly ShareDefinition Docs = new("docs", "/srv/docs");
    private static readonly ShareDefinition Homes = new("users", "/srv/users") { IsUserHomes = true };

    private readonly Mock<ISearchExclusionService> _service = new();

    private SearchHitExclusions Sut()
    {
        var auth = new Mock<AuthenticationStateProvider>();
        auth.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "anna")], "test"))));
        var users = new Mock<IUserContextFactory>();
        users.Setup(u => u.CreateByUsernameAsync("anna")).ReturnsAsync(Caller);
        var shares = new Mock<IShareRepository>();
        shares.Setup(s => s.GetByNameAsync("docs")).ReturnsAsync(Docs);
        shares.Setup(s => s.GetByNameAsync("users")).ReturnsAsync(Homes);
        _service.Setup(s => s.SetHiddenForMeAsync(Caller, It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), true, default))
            .ReturnsAsync(SearchExclusionResult.Ok);
        return new SearchHitExclusions(auth.Object, users.Object, shares.Object, _service.Object);
    }

    private static FileDocument Hit(string share, string path, bool dir = false) => new()
    {
        Id = path, FileName = Path.GetFileName(path), ShareName = share, AbsolutePath = "/x/" + path,
        SharePath = path, FileType = "", IsDirectory = dir
    };

    [Fact]
    public async Task Share_hit_is_hidden_under_its_share_path()
    {
        Assert.Equal(SearchExclusionResult.Ok, await Sut().HideForMeAsync(SearchExcludeTarget.Of(Hit("docs", "a/b", dir: true))));

        _service.Verify(s => s.SetHiddenForMeAsync(Caller, Docs.Id, "a/b", true, true, default), Times.Once);
    }

    [Fact]
    public async Task Own_home_hit_is_hidden_under_the_real_home_path()
    {
        await Sut().HideForMeAsync(SearchExcludeTarget.Of(Hit(SearchHitNavigation.HomeRoute, "notes/x.txt")));

        _service.Verify(s => s.SetHiddenForMeAsync(Caller, Homes.Id, $"{Anna.Id}/notes/x.txt", false, true, default), Times.Once);
    }

    [Fact]
    public async Task Unknown_share_is_not_found()
        => Assert.Equal(SearchExclusionResult.NotFound, await Sut().HideForMeAsync(SearchExcludeTarget.Of(Hit("gone", "a"))));

    // ── Tree nodes: a folder on the way to a hit carries no hit of its own ──

    [Fact]
    public void Folder_on_the_way_to_a_hit_can_be_excluded()
    {
        var roots = SearchResultTree.Build([Hit("docs", "projects/2019/a.txt")]);
        var folder = roots[0].Children[0];

        Assert.Null(folder.Hit);
        Assert.True(SearchExcludeTarget.CanExclude(folder));
        Assert.Equal(new SearchExcludeTarget("docs", "projects", "projects", true), SearchExcludeTarget.Of(folder));
    }

    [Fact]
    public void Share_root_excludes_the_whole_share()
    {
        var root = SearchResultTree.Build([Hit("docs", "a.txt")])[0];

        Assert.True(SearchExcludeTarget.CanExclude(root));
        Assert.Equal(new SearchExcludeTarget("docs", "", "docs", true), SearchExcludeTarget.Of(root));
    }

    [Fact]
    public void Hit_that_is_hidden_already_offers_no_exclude()
    {
        var hit = Hit("docs", "a.txt");
        hit.HiddenReason = SearchHiddenReason.Own;
        var node = SearchResultTree.Build([hit])[0].Children[0];

        Assert.False(SearchExcludeTarget.CanExclude(node));
    }

    [Fact]
    public async Task Own_home_root_is_hidden_as_the_home_folder()
    {
        await Sut().HideForMeAsync(new SearchExcludeTarget(SearchHitNavigation.HomeRoute, "", "user", true));

        _service.Verify(s => s.SetHiddenForMeAsync(Caller, Homes.Id, Anna.Id.ToString(), true, true, default), Times.Once);
    }
}
