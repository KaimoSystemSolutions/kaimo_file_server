using System.Security.Claims;
using Bunit;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security.Acl;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Web.Components.Search;
using Kaimo_File_Server.Web.Services.Files;
using Kaimo_File_Server.Web.Services.Ui;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;
using Kaimo_File_Server.Web.Tests.Services;

namespace Kaimo_File_Server.Web.Tests.Search;

/// <summary>
/// A user without access to the Settings page (same gate as its MainLayout link) gets no
/// "Settings" scope in the global search; outside the file browser it defaults to all shares.
/// </summary>
public sealed class GlobalSearchSettingsScopeTests
{
    private readonly UserContext _actor = new(new User(Guid.NewGuid(), "Rita", "rita", "hash", "nt"), [], [], []);
    private readonly Mock<IManagementAuthService> _mgmt = new();

    public GlobalSearchSettingsScopeTests()
    {
        _mgmt.Setup(m => m.GetAuthorizedShareIdsAnyAsync(_actor, It.IsAny<ManagementPermission>()))
            .ReturnsAsync(AuthorizedScopeResult.LimitedTo([]));
        _mgmt.Setup(m => m.HasAnyPermissionAsync(_actor, It.IsAny<ManagementPermission>())).ReturnsAsync(false);
        _mgmt.Setup(m => m.GetEffectivePermissionsAtAsync(_actor, ScopeType.Global, Guid.Empty))
            .ReturnsAsync(ManagementPermission.None);
    }

    [Fact]
    public void NoRights_OutsideBrowser_DefaultsToAllShares_AndHidesSettings()
    {
        using var ctx = CreateContext();
        var select = ctx.Render<GlobalSearch>().Find("select.search-scope-select");

        Assert.Equal("global", select.GetAttribute("value"));
        Assert.DoesNotContain(select.QuerySelectorAll("option"), o => o.GetAttribute("value") == "dest");
    }

    [Fact]
    public void NoRights_InFileBrowser_HidesSettings()
    {
        using var ctx = CreateContext();
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("/files/docs");
        var select = ctx.Render<GlobalSearch>().Find("select.search-scope-select");

        Assert.Equal("folder", select.GetAttribute("value"));
        Assert.DoesNotContain(select.QuerySelectorAll("option"), o => o.GetAttribute("value") == "dest");
    }

    [Fact]
    public void WithSettingsRight_DefaultStaysSettings()
    {
        _mgmt.Setup(m => m.GetEffectivePermissionsAtAsync(_actor, ScopeType.Global, Guid.Empty))
            .ReturnsAsync(ManagementPermission.ManageSystemSettings);
        using var ctx = CreateContext();
        var select = ctx.Render<GlobalSearch>().Find("select.search-scope-select");

        Assert.Equal("dest", select.GetAttribute("value"));
        Assert.Contains(select.QuerySelectorAll("option"), o => o.GetAttribute("value") == "dest");
    }

    private BunitContext CreateContext()
    {
        var shares = new Mock<IShareRepository>();
        shares.Setup(s => s.GetAllAsync()).ReturnsAsync(new List<ShareDefinition>());
        var contexts = new Mock<IUserContextFactory>();
        contexts.Setup(c => c.CreateByUsernameAsync("rita")).ReturnsAsync(_actor);
        var auth = new Mock<AuthenticationStateProvider>();
        auth.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "rita")], "test"))));

        var ctx = new BunitContext();
        ctx.Services.AddSingleton(new Kaimo_File_Server.Web.Services.Ui.ToastService());
        ctx.Services.AddSingleton(new Kaimo_File_Server.Web.Services.Search.SearchHitExclusions(
            Mock.Of<AuthenticationStateProvider>(), Mock.Of<IUserContextFactory>(), Mock.Of<IShareRepository>(), Mock.Of<ISearchExclusionService>()));
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        ctx.Services.AddSingleton(new AssetProvider(env.Object));
        ctx.Services.AddSingleton(Mock.Of<ISearchService>());
        ctx.Services.AddSingleton(contexts.Object);
        ctx.Services.AddSingleton(_mgmt.Object);
        ctx.Services.AddSingleton(auth.Object);
        ctx.Services.AddSingleton(new FileSelectionCoordinator());
        ctx.Services.AddSingleton(new SearchResultsCoordinator());
        ctx.Services.AddSingleton(shares.Object);
        ctx.Services.AddSingleton(Mock.Of<IAclService>());
        ctx.Services.AddSingleton(new HomeFolderSearch(Mock.Of<IUserRepository>(), shares.Object, Mock.Of<Kaimo_File_Server.Core.Services.File.IFileServiceFactory>(), _mgmt.Object));
        return ctx;
    }
}
