using System.Security.Claims;
using Bunit;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security.Acl;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Search;
using Kaimo_File_Server.Web.Components.Search;
using Kaimo_File_Server.Web.Services.Files;
using Kaimo_File_Server.Web.Services.Search;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Search;

/// <summary>Right click on a hit in the search bar's dropdown: go to it, or exclude it from search.</summary>
public sealed class GlobalSearchContextMenuTests
{
    private readonly UserContext _actor = new(new User(Guid.NewGuid(), "Rita", "rita", "hash", "nt"), [], [], []);
    private static readonly ShareDefinition Docs = new("docs", "/srv/docs");
    private readonly Mock<ISearchService> _search = new();
    private readonly Mock<ISearchExclusionService> _exclusions = new();

    private static FileDocument Hit(string path, bool dir) => new()
    {
        Id = "docs:" + path, FileName = Path.GetFileName(path), ShareName = "docs", SharePath = path,
        AbsolutePath = "/srv/docs/" + path, FileType = "", IsDirectory = dir,
    };

    [Theory]
    [InlineData("reports", true)]
    [InlineData("reports/q1.txt", false)]
    public void Right_click_offers_exclude_for_files_and_folders(string path, bool dir)
    {
        using var ctx = Context(Hit(path, dir));
        var cut = Search(ctx);

        cut.Find(".search-file-results .search-result-item").ContextMenu();

        // The event may be queued while the bar is still rendering the search: wait for the menu.
        var menu = cut.WaitForElement(".context-menu", TimeSpan.FromSeconds(3));
        Assert.Contains(Resources.Web_Search_Exclude, menu.TextContent);
        Assert.Contains(dir ? Resources.Web_SearchResults_OpenFolder : Resources.Web_Search_GoToFile, menu.TextContent);
    }

    [Fact]
    public void Right_clicked_hit_looks_selected_while_the_menu_is_open()
    {
        using var ctx = Context(Hit("reports", true));
        var cut = Search(ctx);
        Assert.DoesNotContain("active", cut.Find(".search-file-results .search-result-item").ClassList);

        cut.Find(".search-file-results .search-result-item").ContextMenu();
        cut.WaitForElement(".context-menu", TimeSpan.FromSeconds(3));

        var item = cut.Find(".search-file-results .search-result-item");
        Assert.Contains("active", item.ClassList);
        Assert.Equal("true", item.GetAttribute("aria-selected"));

        // Closing the menu (click beside it) ends the selection: hover alone marks rows again.
        cut.Find(".context-menu-backdrop").Click();
        cut.WaitForAssertion(() => Assert.DoesNotContain("active", cut.Find(".search-file-results .search-result-item").ClassList));
    }

    [Fact]
    public void Choosing_exclude_ends_the_selection_too()
    {
        using var ctx = Context(Hit("reports", true));
        var cut = Search(ctx);

        cut.Find(".search-file-results .search-result-item").ContextMenu();
        cut.WaitForElement(".context-menu", TimeSpan.FromSeconds(3));
        cut.FindAll(".context-menu button").Single(b => b.TextContent.Contains(Resources.Web_Search_Exclude)).Click();

        cut.WaitForAssertion(() => Assert.DoesNotContain("active", cut.Find(".search-file-results .search-result-item").ClassList));
    }

    [Fact]
    public void Exclude_asks_first_then_hides_and_searches_again()
    {
        _exclusions.Setup(e => e.SetHiddenForMeAsync(_actor, Docs.Id, "reports", true, true, default))
            .ReturnsAsync(SearchExclusionResult.Ok);
        using var ctx = Context(Hit("reports", true));
        var cut = Search(ctx);

        cut.Find(".search-file-results .search-result-item").ContextMenu();
        cut.WaitForElement(".context-menu", TimeSpan.FromSeconds(3));
        cut.FindAll(".context-menu button").Single(b => b.TextContent.Contains(Resources.Web_Search_Exclude)).Click();
        _exclusions.VerifyNoOtherCalls();   // nothing happens before the warning is confirmed

        cut.WaitForElement(".modal-dialog .btn-primary", TimeSpan.FromSeconds(3)).Click();

        cut.WaitForAssertion(() => _exclusions.Verify(
            e => e.SetHiddenForMeAsync(_actor, Docs.Id, "reports", true, true, default), Times.Once));
        cut.WaitForAssertion(() => _search.Verify(s => s.SearchAsync("repo", _actor, It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<int?>()), Times.Exactly(2)));
    }

    /// <summary>Placing the menu is a convenience: a script error there must not end the circuit.</summary>
    [Fact]
    public void Menu_opens_even_when_the_browser_cannot_place_it()
    {
        using var ctx = Context(Hit("reports", true));
        ctx.JSInterop.SetupVoid("contextMenu.reposition", _ => true).SetException(new Microsoft.JSInterop.JSException("gone"));
        var cut = Search(ctx);

        cut.Find(".search-file-results .search-result-item").ContextMenu();
        cut.WaitForElement(".context-menu", TimeSpan.FromSeconds(3));

        cut.WaitForAssertion(() => ctx.JSInterop.VerifyInvoke("contextMenu.reposition"));
        Assert.False(ctx.Renderer.UnhandledException.IsCompleted);
    }

    private IRenderedComponent<GlobalSearch> Search(BunitContext ctx)
    {
        var cut = ctx.Render<GlobalSearch>();
        cut.Find("select.search-scope-select").Change("global");
        cut.Find("input.search-input").Input("repo");
        cut.WaitForAssertion(() => cut.Find(".search-file-results .search-result-item"), TimeSpan.FromSeconds(3));
        return cut;
    }

    private BunitContext Context(FileDocument hit)
    {
        _search.Setup(s => s.SearchAsync("repo", It.IsAny<UserContext>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<int?>()))
            .ReturnsAsync(() => [Hit(hit.SharePath, hit.IsDirectory)]);
        var contexts = new Mock<IUserContextFactory>();
        contexts.Setup(c => c.CreateByUsernameAsync("rita")).ReturnsAsync(_actor);
        var auth = new Mock<AuthenticationStateProvider>();
        auth.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "rita")], "test"))));
        var mgmt = new Mock<IManagementAuthService>();
        mgmt.Setup(m => m.GetAuthorizedShareIdsAnyAsync(_actor, It.IsAny<ManagementPermission>()))
            .ReturnsAsync(AuthorizedScopeResult.LimitedTo([]));
        var shares = new Mock<IShareRepository>();
        shares.Setup(s => s.GetAllAsync()).ReturnsAsync([]);
        shares.Setup(s => s.GetByNameAsync("docs")).ReturnsAsync(Docs);
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());

        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(new AssetProvider(env.Object));
        ctx.Services.AddSingleton(_search.Object);
        ctx.Services.AddSingleton(contexts.Object);
        ctx.Services.AddSingleton(mgmt.Object);
        ctx.Services.AddSingleton(auth.Object);
        ctx.Services.AddSingleton(new FileSelectionCoordinator());
        ctx.Services.AddSingleton(new SearchResultsCoordinator());
        ctx.Services.AddSingleton(shares.Object);
        ctx.Services.AddSingleton(Mock.Of<IAclService>());
        ctx.Services.AddSingleton(new HomeFolderSearch(Mock.Of<IUserRepository>(), shares.Object, Mock.Of<Kaimo_File_Server.Core.Services.File.IFileServiceFactory>(), mgmt.Object));
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddSingleton(Mock.Of<Kaimo_File_Server.Infrastructure.Configuration.IConfigRepository>());
        ctx.Services.AddSingleton(new SearchHitExclusions(auth.Object, contexts.Object, shares.Object, _exclusions.Object));
        return ctx;
    }
}
