using System.Globalization;
using Bunit;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Security.Authentication;
using Kaimo_File_Server.Infrastructure;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Infrastructure.Repositories.Shares;
using Kaimo_File_Server.Infrastructure.Services.Identity;
using Kaimo_File_Server.Web.Components.Pages.ShareLinks;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services.Downloads;
using Kaimo_File_Server.Web.Services.ShareLinks;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Pages;

/// <summary>The share-link administration page over the real view model, service and database.</summary>
public sealed class ShareLinkListPageTests : DatabaseTestBase, IDisposable
{
    private const long GiB = 1L << 30;

    private readonly BunitContext _ctx = new();
    private readonly CultureInfo _previousUi = CultureInfo.CurrentUICulture;
    private readonly CultureInfo _previous = CultureInfo.CurrentCulture;
    private readonly ShareLinkRepository _links;
    private readonly ShareDefinition _share;
    private readonly User _admin;

    public ShareLinkListPageTests()
    {
        CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture = new CultureInfo("en");
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        _links = new ShareLinkRepository(DbFactory);
        _share = SeedShare("projects");
        _admin = SeedUser("admin");
        MakeAdmin();

        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        _ctx.Services.AddSingleton(new AssetProvider(env.Object));
        _ctx.Services.AddSingleton(new ToastService());
        _ctx.Services.AddSingleton(new DateFormatService(Mock.Of<IConfigRepository>()));

        var auth = BuildManagementAuthService();
        var contexts = new UserContextFactory(DbFactory);
        var state = AuthStateFor(_admin.Username);
        var service = new ShareLinkService(_links, new ConfigRepository(DbFactory, new MemoryCache(new MemoryCacheOptions())),
            new PasswordService(), new LoginThrottle(), auth, contexts, state, new PublicDownloadTicketStore());
        _ctx.Services.AddSingleton(service);
        _ctx.Services.AddSingleton(new ShareLinkListViewModel(_links, ShareRepo(), UserRepo(), auth, contexts, state,
            service, NullLogger<ShareLinkListViewModel>.Instance));
    }

    private void MakeAdmin()
    {
        using var db = NewContext();
        var role = new Role(Guid.NewGuid(), "Admin", ManagementPermission.FullAdmin);
        db.Roles.Add(role);
        db.ScopedRoleAssignments.Add(new ScopedRoleAssignment(_admin.Id, role.Id, ScopeType.Global, Guid.Empty));
        db.SaveChanges();
    }

    private async Task<(IRenderedComponent<ShareLinkList> Page, Guid Id)> OpenAsync(bool enabled = true, long? maxFileSize = null)
    {
        var link = await _links.CreateAsync(new ShareLink
        {
            Token = "token", ShareId = _share.Id, RootRelativePath = "inbox", IsDirectory = true, DisplayName = "Inbox",
            CreatedByUserId = _admin.Id, IsEnabled = enabled, Kind = ShareLinkKind.Upload, MaxFileSizeBytes = maxFileSize,
        });
        var page = _ctx.Render<ShareLinkList>();
        page.WaitForAssertion(() => page.FindAll("[role=tab]"));
        page.FindAll("[role=tab]").Single(t => t.TextContent.Contains("Upload")).Click();
        page.Find(".sharelink-row").Click();
        return (page, link.Id);
    }

    private static void ClickMenu(IRenderedComponent<ShareLinkList> page, string label)
    {
        page.Find(".detail-head-more").Click();
        page.FindAll("[role=menuitem]").Single(m => m.TextContent.Trim() == label).Click();
    }

    [Fact]
    public async Task DisabledLink_CanBeEnabledAgainFromTheSameMenu()
    {
        var (page, id) = await OpenAsync();

        ClickMenu(page, "Disable");
        Assert.False((await _links.GetByIdAsync(id))!.IsEnabled);

        ClickMenu(page, "Enable");
        Assert.True((await _links.GetByIdAsync(id))!.IsEnabled);
    }

    [Fact]
    public async Task Details_ShowSizesInBothUnitSystems()
    {
        var (page, _) = await OpenAsync(maxFileSize: 2 * GiB);
        Assert.Contains("2 GiB (2.15 GB)", page.Markup);
    }

    [Fact]
    public async Task Edit_SizeAboveTheCeiling_CannotBeSaved_AValidOneCan()
    {
        var (page, id) = await OpenAsync(maxFileSize: 2 * GiB);
        page.FindAll("button").Single(b => b.TextContent.Trim() == "Edit").Click();

        page.Find("#sharelink-max-file-size").Input("5");
        Assert.True(page.Find(".detail-actions .btn-primary").HasAttribute("disabled"));

        page.Find("#sharelink-max-file-size").Input("3");
        await page.Find(".detail-actions .btn-primary").ClickAsync(new());
        Assert.Equal(3 * GiB, (await _links.GetByIdAsync(id))!.MaxFileSizeBytes);
    }

    [Fact]
    public async Task Edit_OverwritingIsOffUntilItIsSwitchedOn()
    {
        var (page, id) = await OpenAsync();
        Assert.False((await _links.GetByIdAsync(id))!.AllowOverwrite);
        page.FindAll("button").Single(b => b.TextContent.Trim() == "Edit").Click();

        page.Find("#sharelink-allow-overwrite").Change(true);
        await page.Find(".detail-actions .btn-primary").ClickAsync(new());

        Assert.True((await _links.GetByIdAsync(id))!.AllowOverwrite);
    }

    /// <summary>The ceiling may be lowered later; the link's other fields must stay editable.</summary>
    [Fact]
    public async Task Edit_UntouchedSizeAboveTheCeiling_DoesNotBlockSaving()
    {
        var (page, id) = await OpenAsync(maxFileSize: 20 * GiB);
        page.FindAll("button").Single(b => b.TextContent.Trim() == "Edit").Click();
        page.Find("input[type=text]").Input("Renamed");

        await page.Find(".detail-actions .btn-primary").ClickAsync(new());

        var stored = (await _links.GetByIdAsync(id))!;
        Assert.Equal(("Renamed", 20 * GiB), (stored.DisplayName, stored.MaxFileSizeBytes!.Value));
    }

    public new void Dispose()
    {
        _ctx.Dispose();
        CultureInfo.CurrentUICulture = _previousUi;
        CultureInfo.CurrentCulture = _previous;
        base.Dispose();
    }
}
