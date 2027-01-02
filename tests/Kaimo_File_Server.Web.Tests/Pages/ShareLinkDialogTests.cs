using System.Globalization;
using Bunit;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Authentication;
using Kaimo_File_Server.Core.Security.Credentials;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Components.Pages.Files.FileBrowser.components;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services;
using Kaimo_File_Server.Web.Services.Downloads;
using Kaimo_File_Server.Web.Services.ShareLinks;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Pages;

/// <summary>The dialog that creates upload links from the file browser.</summary>
public sealed class ShareLinkDialogTests : IDisposable
{
    private readonly BunitContext _ctx = new();
    private readonly CultureInfo _previousUi = CultureInfo.CurrentUICulture;
    private readonly Mock<IFileBrowserViewModel> _vm = new();
    private readonly Mock<IShareLinkRepository> _links = new();
    private ShareLink? _created;

    public ShareLinkDialogTests()
    {
        CultureInfo.CurrentUICulture = new CultureInfo("en");
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;

        var share = new ShareDefinition("docs", "/data/docs") { Id = Guid.NewGuid(), IsEnabled = true };
        var actor = new UserContext(new User(Guid.NewGuid(), "Creator", "creator", "hash", "nt"), [], [], []);
        _vm.SetupGet(v => v.CurrentBrowserShare).Returns(new BrowserShareInfo(share.Id, share.Name, BrowserShareKind.Local));
        _vm.Setup(v => v.ShareRelativeOf(It.IsAny<FileMetadata>())).Returns("inbox");
        _vm.Setup(v => v.DisplayNameOf(It.IsAny<FileMetadata>())).Returns("inbox");

        _links.Setup(r => r.CreateAsync(It.IsAny<ShareLink>())).ReturnsAsync((ShareLink l) => _created = l);
        var config = new Mock<IConfigRepository> { DefaultValueProvider = DefaultValueProvider.Empty };
        config.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<ServerDomainSettings>())).ReturnsAsync(ServerDomainSettings.Default());
        config.Setup(c => c.GetAsync(ShareLinkSettings.ConfigKey, It.IsAny<ShareLinkSettings>()))
            .ReturnsAsync(new ShareLinkSettings { AllowUploadLinks = true });
        var auth = new Mock<IManagementAuthService>();
        auth.Setup(m => m.CanManageShareAsync(actor, share.Id, It.IsAny<ManagementPermission>())).ReturnsAsync(true);
        var contexts = new Mock<IUserContextFactory>();
        contexts.Setup(c => c.CreateByUsernameAsync("creator")).ReturnsAsync(actor);
        var shares = new Mock<IShareRepository>();
        shares.Setup(s => s.GetByIdAsync(share.Id)).ReturnsAsync(share);
        var fs = new Mock<IFileService>();
        fs.Setup(f => f.CanCreateAsync(It.IsAny<string>(), actor)).ReturnsAsync(true);
        var fileServices = new Mock<IFileServiceFactory>();
        fileServices.Setup(f => f.CreateForShare(share)).Returns(fs.Object);
        var state = new Mock<AuthenticationStateProvider>();
        state.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(new(
            new System.Security.Claims.ClaimsIdentity([new(System.Security.Claims.ClaimTypes.Name, "creator")], "test"))));

        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        _ctx.Services.AddSingleton(new AssetProvider(env.Object));
        _ctx.Services.AddSingleton(new ToastService());
        _ctx.Services.AddSingleton(new DateFormatService(config.Object));
        _ctx.Services.AddSingleton(new ShareLinkService(_links.Object, config.Object, Mock.Of<IPasswordService>(),
            new LoginThrottle(), auth.Object, contexts.Object, state.Object, new PublicDownloadTicketStore(),
            shares: shares.Object, fileServices: fileServices.Object));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewUploadLink_AllowsOverwriting_OnlyWhenSwitchedOn(bool allow)
    {
        var dialog = _ctx.Render<ShareLinkDialog>(p => p.Add(d => d.VM, _vm.Object));
        await dialog.InvokeAsync(() => dialog.Instance.Open(new FileMetadata { Name = "inbox", IsDirectory = true }, ShareLinkKind.Upload));
        dialog.Find("input[type=text]").Input("Inbox");
        if (allow) dialog.Find("#sharelink-allow-overwrite").Change(true);

        await dialog.Find(".sharelink-actions .btn-primary").ClickAsync(new());

        Assert.Equal(allow, _created!.AllowOverwrite);
    }

    [Fact]
    public async Task DownloadLink_HasNoOverwriteSwitch()
    {
        var dialog = _ctx.Render<ShareLinkDialog>(p => p.Add(d => d.VM, _vm.Object));
        await dialog.InvokeAsync(() => dialog.Instance.Open(new FileMetadata { Name = "inbox", IsDirectory = true }));

        Assert.Empty(dialog.FindAll("#sharelink-allow-overwrite"));
    }

    [Theory]
    [InlineData(ShareLinkKind.Download)]
    [InlineData(ShareLinkKind.Upload)]
    public async Task CreatedLink_IsReportedOnce_SoTheBrowserCanShowItsEmblem(ShareLinkKind kind)
    {
        Assert.Equal(1, await CreateAndCountReportsAsync(kind));
    }

    [Fact]
    public async Task FailedCreation_IsNotReported()
    {
        _links.Setup(r => r.CreateAsync(It.IsAny<ShareLink>())).ThrowsAsync(new InvalidOperationException());

        Assert.Equal(0, await CreateAndCountReportsAsync(ShareLinkKind.Upload));
    }

    private async Task<int> CreateAndCountReportsAsync(ShareLinkKind kind)
    {
        var reports = 0;
        var dialog = _ctx.Render<ShareLinkDialog>(p => p.Add(d => d.VM, _vm.Object).Add(d => d.OnCreated, () => { reports++; }));
        await dialog.InvokeAsync(() => dialog.Instance.Open(new FileMetadata { Name = "inbox", IsDirectory = true }, kind));
        dialog.Find("input[type=text]").Input("Inbox");
        await dialog.Find(".sharelink-actions .btn-primary").ClickAsync(new());
        return reports;
    }

    public void Dispose()
    {
        CultureInfo.CurrentUICulture = _previousUi;
        _ctx.Dispose();
    }
}
