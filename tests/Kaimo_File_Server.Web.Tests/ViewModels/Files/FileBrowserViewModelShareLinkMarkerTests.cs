using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security.Demo;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services.Downloads;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Files;

/// <summary>
/// Pins the public-link emblems of the file browser: a folder with a download and an upload link
/// offers both, and links created while the folder is open appear without reloading the listing.
/// </summary>
public class FileBrowserViewModelShareLinkMarkerTests : DatabaseTestBase
{
    private readonly ShareDefinition _share;
    private readonly ShareDefinition _other;
    private readonly Mock<IShareLinkRepository> _links = new();
    private readonly FileBrowserViewModel _sut;

    public FileBrowserViewModelShareLinkMarkerTests()
    {
        var alice = SeedUser("alice", "Alice");
        _share = SeedShare("docs");
        _other = SeedShare("other");
        HasLinks();

        var fileService = new Mock<IFileService>();
        fileService
            .Setup(s => s.ListAsync(It.IsAny<string>(), It.IsAny<UserContext>()))
            .ReturnsAsync(new List<FileMetadata>());
        var fileServices = new Mock<IFileServiceFactory>();
        fileServices.Setup(f => f.CreateForShare(It.IsAny<ShareDefinition>())).Returns(fileService.Object);
        var syncRepo = new Mock<ISyncDefinitionRepository>();
        syncRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        _sut = new FileBrowserViewModel(
            fileServices.Object, ShareRepo(), DbFactory,
            UserContextFactoryFor((alice.Username, ContextFor(alice))).Object, new Mock<IManagementAuthService>().Object,
            AuthStateFor(alice.Username), NullLogger<FileBrowserViewModel>.Instance,
            new Mock<ISearchService>().Object, UserRepo(), new FileDownloadTicketStore(),
            new ZipDownloadTicketStore(), new DemoModeOptions(), syncRepo.Object, _links.Object);
    }

    private void HasLinks(params ShareLink[] links)
        => _links.Setup(r => r.ListForSharesAsync(It.IsAny<IEnumerable<Guid>>())).ReturnsAsync([.. links]);

    private ShareLink Link(ShareLinkKind kind) => new()
    {
        Id = Guid.NewGuid(), ShareId = _share.Id, RootRelativePath = "inbox", IsDirectory = true, Kind = kind,
    };

    private static FileMetadata Inbox(ShareDefinition share)
        => new() { Path = $"{share.Path}/inbox", Name = "inbox", IsDirectory = true };

    [Fact]
    public async Task LinksCreatedWhileTheFolderIsOpen_ShowBothEmblemsAfterReload()
    {
        await _sut.LoadShareAsync(_share.Name);
        Assert.Null(_sut.ErrorMessage);
        Assert.Null(_sut.GetShareLinkId(Inbox(_share), ShareLinkKind.Download));
        Assert.Null(_sut.GetShareLinkId(Inbox(_share), ShareLinkKind.Upload));
        var download = Link(ShareLinkKind.Download);
        var upload = Link(ShareLinkKind.Upload);

        HasLinks(upload, download);
        await _sut.ReloadShareLinksAsync();

        Assert.Equal(download.Id, _sut.GetShareLinkId(Inbox(_share), ShareLinkKind.Download));
        Assert.Equal(upload.Id, _sut.GetShareLinkId(Inbox(_share), ShareLinkKind.Upload));
    }

    [Fact]
    public async Task FailedReload_KeepsTheKnownEmblems()
    {
        var download = Link(ShareLinkKind.Download);
        HasLinks(download);
        await _sut.LoadShareAsync(_share.Name);

        _links.Setup(r => r.ListForSharesAsync(It.IsAny<IEnumerable<Guid>>())).ThrowsAsync(new InvalidOperationException());
        await _sut.ReloadShareLinksAsync();

        Assert.Equal(download.Id, _sut.GetShareLinkId(Inbox(_share), ShareLinkKind.Download));
    }

    [Fact]
    public async Task ReloadFinishingAfterShareSwitch_DoesNotLeakIntoTheNewShare()
    {
        await _sut.LoadShareAsync(_share.Name);
        var pending = new TaskCompletionSource<List<ShareLink>>();
        _links.Setup(r => r.ListForSharesAsync(It.IsAny<IEnumerable<Guid>>())).Returns(pending.Task);
        var reload = _sut.ReloadShareLinksAsync();

        HasLinks();
        await _sut.LoadShareAsync(_other.Name);
        pending.SetResult([Link(ShareLinkKind.Download)]);
        await reload;

        Assert.Null(_sut.GetShareLinkId(Inbox(_other), ShareLinkKind.Download));
    }
}
