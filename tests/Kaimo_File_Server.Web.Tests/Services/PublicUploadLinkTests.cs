using System.Security.Claims;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Authentication;
using Kaimo_File_Server.Core.Security.Credentials;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Auditing;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Services.Downloads;
using Kaimo_File_Server.Web.Services.ShareLinks;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Services;

/// <summary>
/// Anonymous upload links: the upload policy on <see cref="ShareLink"/>, the upload flow of
/// <see cref="PublicUploadService"/> (validation, reservation, never overwriting, releasing a
/// failed reservation) and the extra checks <see cref="ShareLinkService.CreateAsync"/> applies
/// to upload links.
/// </summary>
public sealed class PublicUploadLinkTests
{
    private readonly ShareDefinition _share = new("docs", "/data/docs") { Id = Guid.NewGuid(), IsEnabled = true };
    private readonly Mock<IShareLinkRepository> _links = new();
    private readonly Mock<IShareRepository> _shares = new();
    private readonly Mock<IFileServiceFactory> _fileServices = new();
    private readonly Mock<IFileService> _fs = new();
    private readonly Mock<IUserContextFactory> _contexts = new();
    private readonly Mock<IConfigRepository> _config = new();
    private readonly Mock<IManagementAuthService> _mgmtAuth = new();
    private readonly ShareLinkSettings _settings = new() { AllowUploadLinks = true };
    private readonly ShareLink _link;
    private readonly UserContext _creator;

    public PublicUploadLinkTests()
    {
        _link = new ShareLink
        {
            Token = "up-token", Kind = ShareLinkKind.Upload, ShareId = _share.Id,
            RootRelativePath = "inbox", IsDirectory = true, CreatedByUserId = Guid.NewGuid(),
        };
        _creator = new UserContext(
            new User(_link.CreatedByUserId, "Creator", "creator", "hash", "nt"), [], [], []);

        _shares.Setup(s => s.GetByIdAsync(_share.Id)).ReturnsAsync(_share);
        _fileServices.Setup(f => f.CreateForShare(It.Is<ShareDefinition>(s => s.Id == _share.Id))).Returns(_fs.Object);
        _contexts.Setup(c => c.CreateByUserIdAsync(_link.CreatedByUserId)).ReturnsAsync(_creator);
        _contexts.Setup(c => c.CreateByUsernameAsync("creator")).ReturnsAsync(_creator);
        _config.Setup(c => c.GetAsync(ShareLinkSettings.ConfigKey, It.IsAny<ShareLinkSettings>()))
            .ReturnsAsync(() => _settings);
        _links.Setup(r => r.TryReserveUploadAsync(_link.Token, It.IsAny<long>())).ReturnsAsync(_link);
        _fs.Setup(f => f.ListAsync("inbox", _creator)).ReturnsAsync([]);
    }

    // ---- Policy ----

    [Fact]
    public void ParseExtensions_NormalizesMixedInput()
        => Assert.Equal([".pdf", ".jpg", ".png"], ShareLink.ParseExtensions(" pdf, .JPG;png ;; "));

    [Theory]
    [InlineData("report.PDF", true)]
    [InlineData("photo.jpg", false)]
    [InlineData("noextension", false)]
    public void IsExtensionAllowed_HonoursAllowlist(string name, bool expected)
        => Assert.Equal(expected, new ShareLink { AllowedExtensions = ".pdf" }.IsExtensionAllowed(name));

    [Fact]
    public void IsCurrentlyActive_FalseWhenByteQuotaUsedUp()
    {
        var link = new ShareLink { Kind = ShareLinkKind.Upload, MaxTotalBytes = 100, UploadedBytes = 100 };
        Assert.False(link.IsCurrentlyActive(DateTime.UtcNow));
        link.UploadedBytes = 99;
        Assert.True(link.IsCurrentlyActive(DateTime.UtcNow));
    }

    [Fact]
    public void EffectiveMaxFileSize_LinkCanOnlyLowerGlobalCeiling()
    {
        var settings = new ShareLinkSettings { MaxUploadFileSizeBytes = 1000 };
        Assert.Equal(1000, settings.EffectiveMaxFileSize(new ShareLink()));
        Assert.Equal(500, settings.EffectiveMaxFileSize(new ShareLink { MaxFileSizeBytes = 500 }));
        Assert.Equal(1000, settings.EffectiveMaxFileSize(new ShareLink { MaxFileSizeBytes = 5000 }));
    }

    // ---- Upload flow ----

    [Fact]
    public async Task Upload_WritesIntoLinkFolderAsCreator_WithSizeCappedStream()
    {
        long? cap = null;
        var result = await Uploader().UploadAsync(_link, "a.txt", 3, max => { cap = max; return new MemoryStream(new byte[3]); });

        Assert.Equal(PublicUploadStatus.Uploaded, result.Status);
        Assert.Equal(3, cap);
        _fs.Verify(f => f.WriteFileAsync("inbox/a.txt", It.IsAny<Stream>(), _creator, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Upload_StripsClientPath()
    {
        await Uploader().UploadAsync(_link, @"..\..\etc\evil.txt", 1, _ => new MemoryStream(new byte[1]));
        _fs.Verify(f => f.WriteFileAsync("inbox/evil.txt", It.IsAny<Stream>(), _creator, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ---- Folder uploads ----
    // Folder existence is probed on disk, so these tests map share paths into a temp folder
    // and let the mocked file service create and delete real directories there.

    private sealed class DiskShare : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("kaimo-public-upload-").FullName;
        public string Abs(string path) => Path.Combine(Root, path.Replace('/', Path.DirectorySeparatorChar));
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private DiskShare UseDisk()
    {
        var disk = new DiskShare();
        _fs.Setup(f => f.CanCreateAsync(It.IsAny<string>(), _creator)).ReturnsAsync(true);
        Directory.CreateDirectory(disk.Abs("inbox"));
        _fs.Setup(f => f.ToAbsolutePath(It.IsAny<string>())).Returns<string>(disk.Abs);
        _fs.Setup(f => f.CreateDirectoryAsync(It.IsAny<string>(), _creator))
            .Callback<string, UserContext>((path, _) => Directory.CreateDirectory(disk.Abs(path)))
            .Returns(Task.CompletedTask);
        _fs.Setup(f => f.DeleteFileAsync(It.IsAny<string>(), _creator, false))
            .Callback<string, UserContext, bool>((path, _, _) => Directory.Delete(disk.Abs(path)))
            .Returns(Task.CompletedTask);
        // Like the real FileService: a missing path is reported as a file, never as missing.
        _fs.Setup(f => f.GetMetadataAsync(It.IsAny<string>(), It.IsAny<UserContext>()))
            .ReturnsAsync(new FileMetadata { IsDirectory = false });
        return disk;
    }

    [Fact]
    public async Task Upload_IntoSubFolder_CreatesMissingFoldersBelowLinkFolder()
    {
        using var disk = UseDisk();
        _fs.Setup(f => f.ListAsync("inbox/Photos/2024", _creator)).ReturnsAsync([]);

        var result = await Uploader().UploadAsync(
            _link, "a.jpg", 1, _ => new MemoryStream(new byte[1]), relativeDir: "Photos/2024");

        Assert.Equal(PublicUploadStatus.Uploaded, result.Status);
        Assert.Equal("Photos/2024/a.jpg", result.StoredName);
        _fs.Verify(f => f.CreateDirectoryAsync("inbox/Photos", _creator), Times.Once);
        _fs.Verify(f => f.CreateDirectoryAsync("inbox/Photos/2024", _creator), Times.Once);
        _fs.Verify(f => f.WriteFileAsync("inbox/Photos/2024/a.jpg", It.IsAny<Stream>(), _creator, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Upload_IntoSubFolder_FailedWrite_RemovesOnlyTheFoldersItCreated()
    {
        using var disk = UseDisk();
        Directory.CreateDirectory(disk.Abs("inbox/Photos"));
        _fs.Setup(f => f.WriteFileAsync(It.IsAny<string>(), It.IsAny<Stream>(), _creator, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var result = await Uploader().UploadAsync(
            _link, "a.jpg", 1, _ => new MemoryStream(new byte[1]), relativeDir: "Photos/2024/Summer");

        Assert.Equal(PublicUploadStatus.Cancelled, result.Status);
        // A cancelled upload must not leave free folders behind; the pre-existing one stays.
        Assert.False(Directory.Exists(disk.Abs("inbox/Photos/2024")));
        Assert.True(Directory.Exists(disk.Abs("inbox/Photos")));
        _fs.Verify(f => f.DeleteFileAsync("inbox/Photos", It.IsAny<UserContext>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task Upload_IntoSubFolder_FailedWrite_KeepsFoldersThatGainedContent()
    {
        using var disk = UseDisk();
        _fs.Setup(f => f.WriteFileAsync(It.IsAny<string>(), It.IsAny<Stream>(), _creator, It.IsAny<CancellationToken>()))
            .Callback(() => File.WriteAllText(disk.Abs("inbox/Photos/other.jpg"), "x")) // another upload landed
            .ThrowsAsync(new IOException("disk full"));

        var result = await Uploader().UploadAsync(
            _link, "a.jpg", 1, _ => new MemoryStream(new byte[1]), relativeDir: "Photos/2024");

        Assert.Equal(PublicUploadStatus.Failed, result.Status);
        Assert.False(Directory.Exists(disk.Abs("inbox/Photos/2024")));
        Assert.True(File.Exists(disk.Abs("inbox/Photos/other.jpg")));
    }

    [Fact]
    public async Task Upload_StorageReserveReached_ReportsStorageFull()
    {
        _fs.Setup(f => f.WriteFileAsync(It.IsAny<string>(), It.IsAny<Stream>(), _creator, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Kaimo_File_Server.Core.Storage.InsufficientStorageException("full"));

        var result = await Uploader().UploadAsync(_link, "a.txt", 1, _ => new MemoryStream(new byte[1]));

        Assert.Equal(PublicUploadStatus.StorageFull, result.Status);
    }

    [Fact]
    public async Task Upload_IntoExistingSubFolder_MergesAndNeverOverwrites()
    {
        using var disk = UseDisk();
        Directory.CreateDirectory(disk.Abs("inbox/Photos"));
        _fs.Setup(f => f.ListAsync("inbox/Photos", _creator)).ReturnsAsync([new FileMetadata { Name = "a.jpg" }]);

        var result = await Uploader().UploadAsync(
            _link, "a.jpg", 1, _ => new MemoryStream(new byte[1]), relativeDir: "Photos");

        Assert.Equal("Photos/a (2).jpg", result.StoredName);
        _fs.Verify(f => f.CreateDirectoryAsync(It.IsAny<string>(), It.IsAny<UserContext>()), Times.Never);
        _fs.Verify(f => f.WriteFileAsync("inbox/Photos/a (2).jpg", It.IsAny<Stream>(), _creator, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../outside")]
    [InlineData("a/../../b")]
    [InlineData("a/./b")]
    [InlineData("1/2/3/4/5/6/7/8/9/10/11/12/13/14/15/16/17")]
    public async Task Upload_InvalidSubFolder_IsRejectedWithoutReservingOrWriting(string relativeDir)
    {
        var result = await Uploader().UploadAsync(_link, "a.txt", 1, _ => Stream.Null, relativeDir: relativeDir);

        Assert.Equal(PublicUploadStatus.InvalidName, result.Status);
        _links.Verify(r => r.TryReserveUploadAsync(It.IsAny<string>(), It.IsAny<long>()), Times.Never);
        _fs.Verify(f => f.CreateDirectoryAsync(It.IsAny<string>(), It.IsAny<UserContext>()), Times.Never);
        _fs.Verify(f => f.WriteFileAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<UserContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // Visitors on Linux/macOS may send names Windows cannot use; they are renamed, not refused.
    [Fact]
    public async Task Upload_WindowsInvalidNames_AreRenamed()
    {
        using var disk = UseDisk();
        _fs.Setup(f => f.ListAsync("inbox/bad_dir/trailing", _creator)).ReturnsAsync([]);

        var result = await Uploader().UploadAsync(
            _link, "a:b.txt", 1, _ => new MemoryStream(new byte[1]), relativeDir: "bad:dir/trailing.");

        Assert.Equal(PublicUploadStatus.Uploaded, result.Status);
        Assert.Equal("bad_dir/trailing/a_b.txt", result.StoredName);
        _fs.Verify(f => f.WriteFileAsync("inbox/bad_dir/trailing/a_b.txt", It.IsAny<Stream>(), _creator, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Upload_SubFolderNameTakenByFile_FailsAndReleasesReservation()
    {
        using var disk = UseDisk();
        File.WriteAllText(disk.Abs("inbox/Photos"), "x");

        var result = await Uploader().UploadAsync(
            _link, "a.jpg", 3, _ => new MemoryStream(new byte[3]), relativeDir: "Photos");

        Assert.Equal(PublicUploadStatus.Failed, result.Status);
        _links.Verify(r => r.ReleaseUploadAsync(_link.Id, 3), Times.Once);
        _fs.Verify(f => f.WriteFileAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<UserContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Upload_NeverOverwrites_PicksNextFreeName()
    {
        _fs.Setup(f => f.ListAsync("inbox", _creator)).ReturnsAsync(
            [new FileMetadata { Name = "a.txt" }, new FileMetadata { Name = "a (2).txt" }]);

        var result = await Uploader().UploadAsync(_link, "a.txt", 1, _ => new MemoryStream(new byte[1]));

        Assert.Equal("a (3).txt", result.StoredName);
        _fs.Verify(f => f.WriteFileAsync("inbox/a (3).txt", It.IsAny<Stream>(), _creator, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>The visitor must not learn that the name was taken.</summary>
    [Fact]
    public async Task Upload_RenamedFile_ReportsTheRequestedNameForTheVisitor()
    {
        _fs.Setup(f => f.ListAsync("inbox", _creator)).ReturnsAsync([new FileMetadata { Name = "a_b.txt" }]);

        var result = await Uploader().UploadAsync(_link, "a:b.txt", 1, _ => new MemoryStream(new byte[1]));

        Assert.Equal("a_b (2).txt", result.StoredName);
        Assert.Equal("a_b.txt", result.VisitorName);
    }

    // ---- Name conflicts ----

    /// <summary>Names are one file for Windows clients whatever their case; the existing spelling stays.</summary>
    [Theory]
    [InlineData("a.txt")]
    [InlineData("A.TXT")]
    public async Task Upload_Overwrite_ReplacesTheExistingFile(string existing)
    {
        _link.AllowOverwrite = true;
        _fs.Setup(f => f.ListAsync("inbox", _creator)).ReturnsAsync([new FileMetadata { Name = existing }]);

        var result = await Uploader().UploadAsync(_link, "a.txt", 1, _ => new MemoryStream(new byte[1]), overwrite: true);

        Assert.Equal(PublicUploadStatus.Uploaded, result.Status);
        _fs.Verify(f => f.WriteFileAsync($"inbox/{existing}", It.IsAny<Stream>(), _creator, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Upload_Overwrite_NeverReplacesAFolder()
    {
        _link.AllowOverwrite = true;
        _fs.Setup(f => f.ListAsync("inbox", _creator)).ReturnsAsync([new FileMetadata { Name = "a.txt", IsDirectory = true }]);

        var result = await Uploader().UploadAsync(_link, "a.txt", 1, _ => new MemoryStream(new byte[1]), overwrite: true);

        Assert.Equal("a (2).txt", result.StoredName);
    }

    /// <summary>The owner decides, not the page: the visitor's choice alone replaces nothing.</summary>
    [Fact]
    public async Task Upload_Overwrite_IsRenamed_WhenTheLinkDoesNotAllowIt()
    {
        _fs.Setup(f => f.ListAsync("inbox", _creator)).ReturnsAsync([new FileMetadata { Name = "a.txt" }]);

        var result = await Uploader().UploadAsync(_link, "a.txt", 1, _ => new MemoryStream(new byte[1]), overwrite: true);

        Assert.Equal("a (2).txt", result.StoredName);
    }

    /// <summary>The page may hold a link loaded before the owner switched overwriting off.</summary>
    [Fact]
    public async Task Upload_Overwrite_UsesTheStoredLink_NotTheOneOfThePage()
    {
        _fs.Setup(f => f.ListAsync("inbox", _creator)).ReturnsAsync([new FileMetadata { Name = "a.txt" }]);
        _link.AllowOverwrite = true;
        _links.Setup(r => r.TryReserveUploadAsync(_link.Token, It.IsAny<long>())).ReturnsAsync(new ShareLink { AllowOverwrite = false });

        var result = await Uploader().UploadAsync(_link, "a.txt", 1, _ => new MemoryStream(new byte[1]), overwrite: true);

        Assert.Equal("a (2).txt", result.StoredName);
    }

    [Fact]
    public async Task FindExisting_ReportsOnlyTakenFileNames_InTheirOwnFolder()
    {
        _fs.Setup(f => f.ListAsync("inbox", _creator)).ReturnsAsync(
            [new FileMetadata { Name = "A.txt" }, new FileMetadata { Name = "x_y.txt" }, new FileMetadata { Name = "folder", IsDirectory = true }]);
        _fs.Setup(f => f.ListAsync("inbox/Photos", _creator)).ReturnsAsync([new FileMetadata { Name = "b.jpg" }]);
        _fs.Setup(f => f.ListAsync("inbox/New", _creator)).ThrowsAsync(new DirectoryNotFoundException());

        var existing = await Uploader().FindExistingAsync(_link,
        [
            ("a.txt", ""), ("x:y.txt", ""), ("folder", ""), ("b.jpg", ""),
            ("b.jpg", "Photos"), ("a.txt", "New"), ("a.txt", "../outside"), ("..", ""),
        ]);

        Assert.Equal([0, 1, 4], existing.Keys.Order());
        Assert.Equal("inbox/Photos/b.jpg", existing[4]);
        _fs.Verify(f => f.ListAsync("inbox", _creator), Times.Once);
    }

    /// <summary>A file the link refuses anyway must not raise the question.</summary>
    [Fact]
    public async Task FindExisting_IgnoresDisallowedTypes()
    {
        _link.AllowedExtensions = ".pdf";
        _fs.Setup(f => f.ListAsync("inbox", _creator)).ReturnsAsync([new FileMetadata { Name = "a.txt" }]);

        Assert.Empty(await Uploader().FindExistingAsync(_link, [("a.txt", "")]));
    }

    [Fact]
    public async Task FindExisting_LooksOnlyIntoTheVisitorsFolder()
    {
        _link.RequireUploaderName = true;
        _fs.Setup(f => f.ListAsync("inbox", _creator)).ReturnsAsync([new FileMetadata { Name = "a.txt" }]);
        _fs.Setup(f => f.ListAsync("inbox/Fritz", _creator)).ReturnsAsync([new FileMetadata { Name = "b.txt" }]);

        var existing = await Uploader().FindExistingAsync(_link, [("a.txt", ""), ("b.txt", "")], "Fritz");

        Assert.Equal([1], existing.Keys);
        Assert.Empty(await Uploader().FindExistingAsync(_link, [("a.txt", "")]));
    }

    [Fact]
    public async Task Upload_RejectsDisallowedTypeAndOversize_WithoutReserving()
    {
        _link.AllowedExtensions = ".pdf";
        _link.MaxFileSizeBytes = 10;
        var sut = Uploader();

        Assert.Equal(PublicUploadStatus.TypeNotAllowed, (await sut.UploadAsync(_link, "x.exe", 1, _ => Stream.Null)).Status);
        Assert.Equal(PublicUploadStatus.TooLarge, (await sut.UploadAsync(_link, "x.pdf", 11, _ => Stream.Null)).Status);
        _links.Verify(r => r.TryReserveUploadAsync(It.IsAny<string>(), It.IsAny<long>()), Times.Never);
    }

    [Fact]
    public async Task Upload_RefusedWhenUploadLinksDisabled_OrForDownloadLink()
    {
        Assert.Equal(PublicUploadStatus.Unavailable,
            (await Uploader().UploadAsync(new ShareLink { Token = "d" }, "a.txt", 1, _ => Stream.Null)).Status);

        _settings.AllowUploadLinks = false;
        Assert.Equal(PublicUploadStatus.Unavailable,
            (await Uploader().UploadAsync(_link, "a.txt", 1, _ => Stream.Null)).Status);
    }

    [Fact]
    public async Task Upload_QuotaExhausted_ReportsQuotaExceeded()
    {
        _links.Setup(r => r.TryReserveUploadAsync(_link.Token, It.IsAny<long>())).ReturnsAsync((ShareLink?)null);
        _links.Setup(r => r.GetByTokenAsync(_link.Token)).ReturnsAsync(_link);

        var result = await Uploader().UploadAsync(_link, "a.txt", 1, _ => Stream.Null);

        Assert.Equal(PublicUploadStatus.QuotaExceeded, result.Status);
        _fs.Verify(f => f.WriteFileAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<UserContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Upload_FailedWrite_ReleasesReservation()
    {
        _fs.Setup(f => f.WriteFileAsync(It.IsAny<string>(), It.IsAny<Stream>(), _creator, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnauthorizedAccessException());

        var result = await Uploader().UploadAsync(_link, "a.txt", 7, _ => new MemoryStream(new byte[7]));

        Assert.Equal(PublicUploadStatus.Failed, result.Status);
        _links.Verify(r => r.ReleaseUploadAsync(_link.Id, 7), Times.Once);
    }

    [Fact]
    public async Task Upload_DisabledCreator_IsUnavailable()
    {
        _contexts.Setup(c => c.CreateByUserIdAsync(_link.CreatedByUserId)).ReturnsAsync(new UserContext(
            new User(_link.CreatedByUserId, "Creator", "creator", "hash", "nt", isEnabled: false), [], [], []));

        var result = await Uploader().UploadAsync(_link, "a.txt", 1, _ => Stream.Null);

        Assert.Equal(PublicUploadStatus.Unavailable, result.Status);
    }

    // ---- One folder per name ----

    private Task<VisitorFolderResult> Claim(string? name, string? address = "10.0.0.5")
        => Uploader().ClaimVisitorFolderAsync(_link, name, address);

    [Theory]
    [InlineData("Fritz", "Fritz")]
    [InlineData("  Fritz Müller ", "Fritz Müller")]
    [InlineData("a/b\\c:d", "a_b_c_d")]
    [InlineData("../Fritz", "_Fritz")]
    [InlineData(".recycle", "recycle")]
    [InlineData("CON", "CON_")]
    [InlineData(".CON", "CON_")]
    [InlineData("Ju\u0308rgen", "J\u00fcrgen")]
    public async Task Claim_CreatesOneFolderDirectlyBelowTheLinkFolder(string name, string expected)
    {
        using var disk = UseDisk();
        _link.RequireUploaderName = true;

        var result = await Claim(name);

        Assert.Equal(new VisitorFolderResult(VisitorFolderStatus.Claimed, expected), result);
        Assert.Equal([expected], Directory.GetDirectories(disk.Root, "*", SearchOption.AllDirectories)
            .Select(d => Path.GetFileName(d)!).Where(d => d != "inbox"));
        Assert.True(Directory.Exists(disk.Abs($"inbox/{expected}")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("..")]
    [InlineData("///")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345")] // 65 characters
    public async Task Claim_UnusableName_IsRefused(string? name)
    {
        using var disk = UseDisk();
        _link.RequireUploaderName = true;

        Assert.Equal(VisitorFolderStatus.InvalidName, (await Claim(name)).Status);
        _fs.Verify(f => f.CreateDirectoryAsync(It.IsAny<string>(), It.IsAny<UserContext>()), Times.Never);
    }

    [Fact]
    public async Task Claim_ExistingFolder_IsShared_InItsOwnSpelling()
    {
        using var disk = UseDisk();
        _link.RequireUploaderName = true;
        var joined = new VisitorFolderResult(VisitorFolderStatus.Claimed, "Fritz");

        Assert.Equal(joined, await Claim("Fritz"));
        Assert.Equal(joined, await Claim("Fritz"));
        Assert.Equal(joined, await Claim("fritz"));
        _fs.Verify(f => f.CreateDirectoryAsync(It.IsAny<string>(), It.IsAny<UserContext>()), Times.Once);
    }

    /// <summary>The visitor cannot change a claimed name, so it must never be a folder that refuses every file.</summary>
    [Fact]
    public async Task Claim_ExistingFolderTheCreatorCannotWriteTo_IsRefused()
    {
        using var disk = UseDisk();
        _link.RequireUploaderName = true;
        Directory.CreateDirectory(disk.Abs("inbox/Archive"));
        _fs.Setup(f => f.CanCreateAsync(It.Is<string>(p => p.StartsWith("inbox/Archive/")), _creator)).ReturnsAsync(false);

        Assert.Equal(new VisitorFolderResult(VisitorFolderStatus.NameTaken), await Claim("archive"));
        Assert.Equal(VisitorFolderStatus.Claimed, (await Claim("Fritz")).Status);
    }

    [Theory]
    [InlineData("Bob\u00a0.")]
    [InlineData(".\u00a0Bob")]
    [InlineData(". \u2003.Bob.\u2003. ")]
    public async Task Upload_GoesIntoExactlyTheClaimedFolder(string name)
    {
        using var disk = UseDisk();
        _link.RequireUploaderName = true;
        _fs.Setup(f => f.ListAsync(It.IsAny<string>(), _creator)).ReturnsAsync([]);

        var claimed = await Claim(name);
        await Uploader().UploadAsync(
            _link, "a.jpg", 1, _ => new MemoryStream(new byte[1]), visitorFolder: claimed.Folder);

        Assert.Equal(new VisitorFolderResult(VisitorFolderStatus.Claimed, "Bob"), claimed);
        Assert.Equal("Bob", Path.GetFileName(Assert.Single(Directory.GetDirectories(disk.Abs("inbox")))));
    }

    [Fact]
    public async Task Claim_NameOfAnExistingFile_IsRefused()
    {
        using var disk = UseDisk();
        _link.RequireUploaderName = true;
        File.WriteAllText(disk.Abs("inbox/notes"), "x");

        Assert.Equal(VisitorFolderStatus.NameTaken, (await Claim("Notes")).Status);
    }

    [Fact]
    public async Task Claim_SameNameAtTheSameTime_BothVisitorsShareOneFolder()
    {
        using var disk = UseDisk();
        _link.RequireUploaderName = true;
        var creating = new TaskCompletionSource();
        _fs.Setup(f => f.CreateDirectoryAsync("inbox/Fritz", _creator)).Returns(async () =>
        {
            await creating.Task;
            Directory.CreateDirectory(disk.Abs("inbox/Fritz"));
        });

        var first = Claim("Fritz");
        var second = Claim("FRITZ");
        creating.SetResult();

        var shared = new VisitorFolderResult(VisitorFolderStatus.Claimed, "Fritz");
        Assert.Equal([shared, shared], await Task.WhenAll(first, second));
        _fs.Verify(f => f.CreateDirectoryAsync(It.IsAny<string>(), It.IsAny<UserContext>()), Times.Once);
    }

    [Fact]
    public async Task Claim_OneAddressCannotCreateFoldersWithoutLimit()
    {
        using var disk = UseDisk();
        _link.RequireUploaderName = true;
        for (var i = 0; i < PublicUploadService.MaxVisitorFoldersPerHour; i++)
            Assert.Equal(VisitorFolderStatus.Claimed, (await Claim($"v{i}")).Status);

        Assert.Equal(VisitorFolderStatus.TooMany, (await Claim("one-more")).Status);
        Assert.Equal(VisitorFolderStatus.Claimed, (await Claim("v0")).Status); // creates nothing
        Assert.Equal(VisitorFolderStatus.Claimed, (await Claim("one-more", "10.0.0.6")).Status);
    }

    /// <summary>One connection owns a whole IPv6 /64 and can write an IPv4 address in two ways.</summary>
    [Theory]
    [InlineData("2001:db8:1:1::{0:x}", "2001:db8:1:2::1")]
    [InlineData("::ffff:10.0.0.5", "::ffff:10.0.0.6")]
    public async Task Claim_AddressesOfOneConnection_ShareOneLimit(string address, string otherConnection)
    {
        using var disk = UseDisk();
        _link.RequireUploaderName = true;
        for (var i = 0; i < PublicUploadService.MaxVisitorFoldersPerHour; i++)
            Assert.Equal(VisitorFolderStatus.Claimed, (await Claim($"v{i}", string.Format(address, i))).Status);

        Assert.Equal(VisitorFolderStatus.TooMany, (await Claim("x", string.Format(address, 0xffff).Replace("::ffff:10.", "10."))).Status);
        Assert.Equal(VisitorFolderStatus.Claimed, (await Claim("x", otherConnection)).Status);
    }

    [Fact]
    public async Task Claim_ManyConnectionsTogetherCannotCreateFoldersWithoutLimit()
    {
        using var disk = UseDisk();
        _link.RequireUploaderName = true;
        _fs.Setup(f => f.CreateDirectoryAsync(It.IsAny<string>(), _creator)).Returns(Task.CompletedTask); // keeps the test fast
        for (var i = 0; i < PublicUploadService.MaxVisitorFoldersPerLinkAndHour; i++)
            Assert.Equal(VisitorFolderStatus.Claimed, (await Claim($"v{i}", $"2001:db8:0:{i:x}::1")).Status);

        Assert.Equal(VisitorFolderStatus.TooMany, (await Claim("one-more", "2001:db8:1::1")).Status);
    }

    [Fact]
    public async Task Claim_RefusedForPlainLinks_AndWhileUploadsAreOff()
    {
        using var disk = UseDisk();
        Assert.Equal(VisitorFolderStatus.Unavailable, (await Claim("Fritz")).Status);

        _link.RequireUploaderName = true;
        _settings.AllowUploadLinks = false;
        Assert.Equal(VisitorFolderStatus.Unavailable, (await Claim("Fritz")).Status);
    }

    [Fact]
    public async Task Upload_IntoVisitorFolder_StoresBelowIt_AndReportsThePathWithoutIt()
    {
        using var disk = UseDisk();
        _link.RequireUploaderName = true;
        Directory.CreateDirectory(disk.Abs("inbox/Fritz"));
        _fs.Setup(f => f.ListAsync(It.IsAny<string>(), _creator)).ReturnsAsync([]);

        var plain = await Uploader().UploadAsync(
            _link, "a.jpg", 1, _ => new MemoryStream(new byte[1]), visitorFolder: "Fritz");
        var nested = await Uploader().UploadAsync(
            _link, "b.jpg", 1, _ => new MemoryStream(new byte[1]), relativeDir: "Photos", visitorFolder: "Fritz");

        Assert.Equal("a.jpg", plain.StoredName);
        Assert.Equal("Photos/b.jpg", nested.StoredName);
        _fs.Verify(f => f.WriteFileAsync("inbox/Fritz/a.jpg", It.IsAny<Stream>(), _creator, It.IsAny<CancellationToken>()), Times.Once);
        _fs.Verify(f => f.WriteFileAsync("inbox/Fritz/Photos/b.jpg", It.IsAny<Stream>(), _creator, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Upload_WithoutTheRequiredName_IsRefused_AndAPlainLinkIgnoresTheName()
    {
        _link.RequireUploaderName = true;
        Assert.Equal(PublicUploadStatus.NameRequired,
            (await Uploader().UploadAsync(_link, "a.txt", 1, _ => Stream.Null)).Status);
        _links.Verify(r => r.TryReserveUploadAsync(It.IsAny<string>(), It.IsAny<long>()), Times.Never);

        _link.RequireUploaderName = false;
        await Uploader().UploadAsync(_link, "a.txt", 1, _ => new MemoryStream(new byte[1]), visitorFolder: "Fritz");
        _fs.Verify(f => f.WriteFileAsync("inbox/a.txt", It.IsAny<Stream>(), _creator, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ---- Creation ----

    [Fact]
    public async Task Create_RequireUploaderName_IsOffByDefault_AndForUploadLinksOnly()
    {
        _mgmtAuth.Setup(m => m.CanManageShareAsync(_creator, _share.Id, It.IsAny<ManagementPermission>())).ReturnsAsync(true);
        _fs.Setup(f => f.CanCreateAsync("inbox/upload.probe", _creator)).ReturnsAsync(true);
        _links.Setup(r => r.CreateAsync(It.IsAny<ShareLink>())).ReturnsAsync((ShareLink l) => l);
        var named = Request(isDirectory: true) with { RequireUploaderName = true };

        Assert.False((await LinkService().CreateAsync(Request(isDirectory: true)))!.RequireUploaderName);
        Assert.True((await LinkService().CreateAsync(named))!.RequireUploaderName);
        Assert.False((await LinkService().CreateAsync(named with { Kind = ShareLinkKind.Download }))!.RequireUploaderName);
    }

    [Fact]
    public async Task Create_AllowOverwrite_IsOffByDefault_AndForUploadLinksOnly()
    {
        _mgmtAuth.Setup(m => m.CanManageShareAsync(_creator, _share.Id, It.IsAny<ManagementPermission>())).ReturnsAsync(true);
        _fs.Setup(f => f.CanCreateAsync("inbox/upload.probe", _creator)).ReturnsAsync(true);
        _links.Setup(r => r.CreateAsync(It.IsAny<ShareLink>())).ReturnsAsync((ShareLink l) => l);
        var overwriting = Request(isDirectory: true) with { AllowOverwrite = true };

        Assert.False((await LinkService().CreateAsync(Request(isDirectory: true)))!.AllowOverwrite);
        Assert.True((await LinkService().CreateAsync(overwriting))!.AllowOverwrite);
        Assert.False((await LinkService().CreateAsync(overwriting with { Kind = ShareLinkKind.Download }))!.AllowOverwrite);
    }

    [Fact]
    public async Task Create_UploadLink_RequiresUploadPermissionFolderAndWriteAccess()
    {
        _mgmtAuth.Setup(m => m.CanManageShareAsync(_creator, _share.Id, ManagementPermission.ManageUploadLinks)).ReturnsAsync(true);
        _mgmtAuth.Setup(m => m.CanManageShareAsync(_creator, _share.Id, ManagementPermission.ManageShareLinks)).ReturnsAsync(false);
        _fs.Setup(f => f.CanCreateAsync("inbox/upload.probe", _creator)).ReturnsAsync(true);
        _links.Setup(r => r.CreateAsync(It.IsAny<ShareLink>())).ReturnsAsync((ShareLink l) => l);
        var service = LinkService();

        var created = await service.CreateAsync(Request(isDirectory: true));
        Assert.NotNull(created);
        Assert.Equal(ShareLinkKind.Upload, created!.Kind);
        Assert.Equal(".pdf;.jpg", created.AllowedExtensions);

        Assert.Null(await service.CreateAsync(Request(isDirectory: false)));   // file target
        Assert.Null(await service.CreateAsync(Request(isDirectory: true) with { Kind = ShareLinkKind.Download })); // no download right

        _fs.Setup(f => f.CanCreateAsync("inbox/upload.probe", _creator)).ReturnsAsync(false);
        Assert.Null(await service.CreateAsync(Request(isDirectory: true)));   // creator cannot write

        _fs.Setup(f => f.CanCreateAsync("inbox/upload.probe", _creator)).ReturnsAsync(true);
        _settings.AllowUploadLinks = false;
        Assert.Null(await service.CreateAsync(Request(isDirectory: true)));   // globally disabled
    }

    [Fact]
    public async Task Create_DownloadLink_RefusedWhileDownloadLinksDisabled()
    {
        _mgmtAuth.Setup(m => m.CanManageShareAsync(_creator, _share.Id, ManagementPermission.ManageShareLinks)).ReturnsAsync(true);
        _links.Setup(r => r.CreateAsync(It.IsAny<ShareLink>())).ReturnsAsync((ShareLink l) => l);
        var download = Request(isDirectory: true) with { Kind = ShareLinkKind.Download };
        var service = LinkService();

        Assert.NotNull(await service.CreateAsync(download));

        _settings.AllowDownloadLinks = false;
        Assert.Null(await service.CreateAsync(download));
    }

    [Fact]
    public void DownloadLinks_EnabledByDefault_AlsoForSettingsStoredBeforeTheSwitch()
    {
        Assert.True(ShareLinkSettings.Default().AllowDownloadLinks);
        var legacy = System.Text.Json.JsonSerializer.Deserialize<ShareLinkSettings>("""{"AllowUploadLinks":true}""")!;
        Assert.True(legacy.AllowDownloadLinks);
        Assert.True(legacy.Allows(ShareLinkKind.Download));
        Assert.True(legacy.Allows(ShareLinkKind.Upload));

        legacy.AllowDownloadLinks = false;
        Assert.False(legacy.Allows(ShareLinkKind.Download));
    }

    // The upload runs with the creator's rights, but it was not the creator who uploaded.
    [Fact]
    public async Task Upload_IsRecordedUnderTheLink_UnlessTheVisitorIsSignedIn()
    {
        _link.DisplayName = "Inbox";
        var actors = new List<AuditActor?>();
        _fs.Setup(f => f.WriteFileAsync(It.IsAny<string>(), It.IsAny<Stream>(), _creator, It.IsAny<CancellationToken>()))
            .Callback(() => actors.Add(AuditActor.Current)).Returns(Task.CompletedTask);
        var visitor = new AuditActor(Guid.NewGuid(), "bert", SecurityChannel.Web);

        await Uploader().UploadAsync(_link, "a.txt", 1, _ => new MemoryStream([1]));
        using (AuditActor.Use(visitor))
            await Uploader().UploadAsync(_link, "b.txt", 1, _ => new MemoryStream([1]));

        Assert.Equal([new AuditActor(null, "Link: Inbox", SecurityChannel.Web), visitor], actors);
    }

    private CreateShareLinkRequest Request(bool isDirectory) => new(
        _share.Id, "inbox", isDirectory, "Inbox", null, null, null, null, null, null,
        Kind: ShareLinkKind.Upload, AllowedExtensions: "pdf, JPG");

    private ShareLinkService LinkService()
    {
        var auth = new Mock<AuthenticationStateProvider>();
        auth.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "creator")], "test"))));
        return new ShareLinkService(
            _links.Object, _config.Object, Mock.Of<IPasswordService>(), new LoginThrottle(),
            _mgmtAuth.Object, _contexts.Object, auth.Object, new PublicDownloadTicketStore(),
            shares: _shares.Object, fileServices: _fileServices.Object);
    }

    private PublicUploadService Uploader()
    {
        var shareLinks = new ShareLinkService(
            _links.Object, _config.Object, Mock.Of<IPasswordService>(), new LoginThrottle(),
            _mgmtAuth.Object, _contexts.Object, Mock.Of<AuthenticationStateProvider>(),
            new PublicDownloadTicketStore());
        return new PublicUploadService(
            _links.Object, _shares.Object, _fileServices.Object, shareLinks,
            NullLogger<PublicUploadService>.Instance);
    }
}
