using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Acl;
using Kaimo_File_Server.Core.Services.Auditing;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Core.Services.Versioning;
using Kaimo_File_Server.Core.Storage;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Services.Files;

/// <summary>
/// Every change of <see cref="FileService"/> leaves exactly one line in the audit log, naming who
/// did it; a failed or merely technical one leaves none.
/// </summary>
public sealed class FileServiceAuditTests
{
    private readonly Mock<IStorageEngine> _storage = new();
    private readonly Mock<IAclService> _acl = new();
    private readonly Mock<IFileOwnershipService> _owners = new();
    private readonly Mock<IFileVersionService> _versions = new();
    private readonly CapturingAuditLog _audit = new();
    private readonly ShareDefinition _share = new("docs", "/data/docs");
    private readonly UserContext _user = new(new User(Guid.NewGuid(), "Anna", "anna", "hash", "nt"), [], [], []);
    private readonly FileService _sut;

    public FileServiceAuditTests()
    {
        _acl.Setup(a => a.HasAccessAsync(It.IsAny<UserContext>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<FilePermission>()))
            .ReturnsAsync(true);
        _storage.Setup(s => s.ToAbsolutePath(It.IsAny<string>())).Returns<string>(p => "/abs/" + p);
        _storage.Setup(s => s.MoveAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync((string _, string target) => target);
        _storage.Setup(s => s.ReadAsync(It.IsAny<string>())).ReturnsAsync(() => new MemoryStream());
        _storage.Setup(s => s.ReadAsync(It.IsAny<string>(), It.IsAny<bool>())).ReturnsAsync(() => new MemoryStream());
        _storage.Setup(s => s.GetMetadataAsync(It.IsAny<string>())).ReturnsAsync(new FileMetadata());
        _versions.Setup(v => v.ReadVersionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DateTime>())).ReturnsAsync(() => new MemoryStream());
        _sut = Service(_share);
    }

    private FileService Service(ShareDefinition share) => new(
        _storage.Object, _acl.Object, searchService: null, share.Id, _versions.Object, _owners.Object,
        recycleRootDepth: share.RecycleRootDepth, audit: new FileAudit(_audit, share));

    private void Existing(string path, bool isDirectory = false)
    {
        _storage.Setup(s => s.ExistsAsync(path)).ReturnsAsync(true);
        _storage.Setup(s => s.IsDirectoryAsync(path)).ReturnsAsync(isDirectory);
    }

    private Mock<IStorageHandle> Handle(string path, bool isDirectory = false, bool dirty = false)
    {
        var handle = new Mock<IStorageHandle>();
        handle.SetupGet(h => h.IsDirectory).Returns(isDirectory);
        handle.SetupGet(h => h.IsDirty).Returns(dirty);
        handle.SetupGet(h => h.AbsolutePath).Returns("/abs/" + path);
        _storage.Setup(s => s.OpenAsync(path, It.IsAny<OpenMode>(), It.IsAny<AccessIntent>(), It.IsAny<ShareIntent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(handle.Object);
        return handle;
    }

    private Task<FileOpenResult> OpenAsync(string path, OpenMode mode = OpenMode.OpenOrCreate, AccessIntent intent = AccessIntent.ReadWrite)
        => _sut.OpenAsync(path, mode, intent, ShareIntent.Read, _user);

    // ── what is recorded ──

    [Fact]
    public async Task Entry_NamesUserShareAndObject()
    {
        await _sut.WriteFileAsync("/a/new.txt", Stream.Null, _user);

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal((AuditAction.Created, AuditTargetType.FileOrFolder, _share.Id.ToString(), "docs/a/new.txt"),
            (entry.Action, entry.TargetType, entry.TargetId, entry.TargetName));
        // Without an ambient actor the rights that were used tell who it was.
        Assert.Equal((_user.User.Id, "anna", null, null), (entry.ActorUserId!.Value, entry.ActorName, entry.Channel, entry.CorrelationId));
    }

    [Fact]
    public async Task AmbientActor_TakesPrecedenceOverTheRightsUsed()
    {
        var run = Guid.NewGuid();
        // An anonymous upload runs with the rights of whoever created the link.
        using (AuditActor.Use(new AuditActor(null, "Link: Inbox", SecurityChannel.Web, run)))
            await _sut.WriteFileAsync("/a.txt", Stream.Null, _user);

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal((null, "Link: Inbox", SecurityChannel.Web, run), (entry.ActorUserId, entry.ActorName, entry.Channel!.Value, entry.CorrelationId!.Value));
    }

    // ── path operations ──

    [Fact]
    public async Task Write_IsCreatedOrChanged()
    {
        Existing("old.txt");

        await _sut.WriteFileAsync("/new.txt", Stream.Null, _user);
        await _sut.WriteFileAsync("/old.txt", Stream.Null, _user);
        await _sut.ReplaceFileAsync("/old.txt", (_, _) => Task.CompletedTask, _user, default);

        Assert.Equal(["Created docs/new.txt", "Changed docs/old.txt", "Changed docs/old.txt"], _audit.Lines);
    }

    [Fact]
    public async Task CreateArchiveAndExtract()
    {
        await _sut.CreateDirectoryAsync("/sub", _user);
        await _sut.CreateFileAsync("/sub/empty.txt", _user);
        await _sut.ArchiveAsync(["/a.txt"], "/pack.zip", "zip", _user);
        await _sut.UnzipAsync("/pack.zip", "/out", _user);

        Assert.Equal(
        [
            "Created docs/sub/", "Created docs/sub/empty.txt", "Created docs/pack.zip",
            "ArchiveExtracted docs/pack.zip -> docs/out/",
        ], _audit.Lines);
    }

    [Fact]
    public async Task Delete_IsRecycledOrDeleted()
    {
        Existing("a.txt");
        Existing("dir", isDirectory: true);
        Existing(".RECYCLE_BIN/a.txt");

        await _sut.DeleteFileAsync("/a.txt", _user, isRecycleEnabled: true);
        await _sut.DeleteFileAsync("/dir", _user, isRecycleEnabled: false);
        await _sut.DeleteFileAsync("/.RECYCLE_BIN/a.txt", _user, isRecycleEnabled: true);

        Assert.Equal(["Recycled docs/a.txt -> docs/.RECYCLE_BIN/a.txt", "Deleted docs/dir/", "Deleted docs/.RECYCLE_BIN/a.txt"], _audit.Lines);
    }

    [Fact]
    public async Task Rename_TellsRenameMoveAndRestoreApart()
    {
        Existing("dir", isDirectory: true);

        await _sut.RenameAsync("/a.txt", "/b.txt", _user);
        await _sut.RenameAsync("/dir", "/sub/dir", _user);
        await _sut.RenameAsync("/.RECYCLE_BIN/a.txt", "/a.txt", _user);

        Assert.Equal(
            ["Renamed docs/a.txt -> docs/b.txt", "Moved docs/dir/ -> docs/sub/dir/", "RestoredFromRecycleBin docs/.RECYCLE_BIN/a.txt -> docs/a.txt"],
            _audit.Lines);
    }

    // Every home has its own bin below its folder.
    [Fact]
    public async Task HomeShare_RecognizesTheBinOfEachHome()
    {
        var homes = new ShareDefinition("users", "/data/users") { IsUserHomes = true };
        Existing("anna/a.txt");

        await Service(homes).DeleteFileAsync("/anna/a.txt", _user, isRecycleEnabled: true);

        Assert.Equal(["Recycled users/anna/a.txt -> users/anna/.RECYCLE_BIN/a.txt"], _audit.Lines);
    }

    [Fact]
    public async Task VersionRestore_IsOneEntry()
    {
        await _sut.RestoreFileVersionAsync("/a.txt", DateTime.UtcNow, _user, allowWithoutBackup: true);

        Assert.Equal(["VersionRestored docs/a.txt"], _audit.Lines);
    }

    // ── open files ──

    [Fact]
    public async Task Session_RecordsCreationAndEveryWrittenClose()
    {
        Handle("new.txt", dirty: true);
        await (await OpenAsync("/new.txt")).Session.DisposeAsync();
        Existing("old.txt");
        Handle("old.txt", dirty: true);
        await (await OpenAsync("/old.txt")).Session.DisposeAsync();
        Handle("old.txt");
        await (await OpenAsync("/old.txt")).Session.DisposeAsync();

        Assert.Equal(["Created docs/new.txt", "Changed docs/new.txt", "Changed docs/old.txt"], _audit.Lines);
    }

    [Fact]
    public async Task Session_RecordsRenameAndDeleteOnClose()
    {
        Existing("a.txt");
        Handle("a.txt").SetupGet(h => h.DeleteOnClose).Returns(true);
        var session = (await OpenAsync("/a.txt")).Session;

        await session.RenameAsync("/b.txt", replaceExisting: false);
        await session.DisposeAsync();

        Assert.Equal(["Renamed docs/a.txt -> docs/b.txt", "Deleted docs/b.txt"], _audit.Lines);
    }

    // ── SMB events ──

    [Theory]
    [InlineData(true, "Created docs/a.txt")]
    [InlineData(false, "Changed docs/a.txt")]
    public async Task ExternalClose_OfAnUnknownFile_IsItsCreation(bool firstSeen, string expected)
    {
        _owners.Setup(o => o.EnsureOwnerAsync(_share.Id, "a.txt", false, _user.User.Id)).ReturnsAsync(firstSeen);

        await _sut.NotifyExternalCloseAsync("/a.txt", _user, () => Task.FromResult(Stream.Null));

        Assert.Equal([expected], _audit.Lines);
    }

    [Fact]
    public async Task ExternalMkdirRenameAndDelete()
    {
        await _sut.NotifyExternalMkdirAsync("/sub", _user);
        await _sut.NotifyExternalRenameAsync("/sub", "/.RECYCLE_BIN/sub", true, Guid.NewGuid());
        await _sut.NotifyExternalDeleteAsync("/.RECYCLE_BIN/sub", true);

        Assert.Equal(["Created docs/sub/", "Recycled docs/sub/ -> docs/.RECYCLE_BIN/sub/", "Deleted docs/.RECYCLE_BIN/sub/"], _audit.Lines);
    }

    // The bridge repeats a failed event, so only the attempt that succeeds may leave a line.
    [Fact]
    public async Task ExternalEvent_ThatIsRetried_IsRecordedOnce()
    {
        _acl.SetupSequence(a => a.DeleteAclAsync(_share.Id, "a.txt")).ThrowsAsync(new TimeoutException()).Returns(Task.CompletedTask);
        _versions.SetupSequence(v => v.CreateVersionAsync(_share.Id, "b.txt", It.IsAny<Stream>(), It.IsAny<string?>()))
            .ThrowsAsync(new TimeoutException()).ReturnsAsync((FileVersion?)null);

        await Assert.ThrowsAsync<AggregateException>(() => _sut.NotifyExternalDeleteAsync("/a.txt", false));
        await _sut.NotifyExternalDeleteAsync("/a.txt", false);
        await Assert.ThrowsAsync<AggregateException>(() => Close());
        await Close();

        Assert.Equal(["Deleted docs/a.txt", "Changed docs/b.txt"], _audit.Lines);

        Task Close() => _sut.NotifyExternalCloseAsync("/b.txt", _user, () => Task.FromResult(Stream.Null));
    }

    // ── what is not recorded ──

    [Fact]
    public async Task ReadingAndTimestamps_LeaveNoEntry()
    {
        Existing("a.txt");
        Handle("a.txt");

        await (await _sut.ReadFileAsync("/a.txt", _user)).DisposeAsync();
        await _sut.SetTimesAsync("/a.txt", _user, new FileTimes(null, DateTime.UtcNow, null));
        await (await OpenAsync("/a.txt", OpenMode.Open, AccessIntent.Read)).Session.DisposeAsync();

        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task FailedOperation_LeavesNoEntry()
    {
        _storage.Setup(s => s.WriteAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException());
        _storage.Setup(s => s.DeleteAsync(It.IsAny<string>())).ThrowsAsync(new IOException());
        _storage.Setup(s => s.RenameFileAsync(It.IsAny<string>(), It.IsAny<string>())).ThrowsAsync(new IOException());

        await Assert.ThrowsAsync<IOException>(() => _sut.WriteFileAsync("/a.txt", Stream.Null, _user));
        await Assert.ThrowsAsync<IOException>(() => _sut.DeleteFileAsync("/a.txt", _user, false));
        await Assert.ThrowsAsync<IOException>(() => _sut.RenameAsync("/a.txt", "/b.txt", _user));

        Assert.Empty(_audit.Entries);
    }

    // The file is gone even when a cleanup behind it fails, and the caller will not repeat it.
    [Fact]
    public async Task DeletedFile_IsRecorded_AlsoWhenTheCleanupFails()
    {
        Existing("a.txt");
        _acl.Setup(a => a.DeleteAclAsync(_share.Id, "a.txt")).ThrowsAsync(new TimeoutException());

        await Assert.ThrowsAsync<AggregateException>(() => _sut.DeleteFileAsync("/a.txt", _user, false));

        Assert.Equal(["Deleted docs/a.txt"], _audit.Lines);
    }

    // Pasting over an existing tree creates its folders again, which changes nothing.
    [Fact]
    public async Task CreateDirectory_ThatExists_LeavesNoEntry()
    {
        Existing("sub", isDirectory: true);

        await _sut.CreateDirectoryAsync("/sub", _user);
        await _sut.CreateDirectoryAsync("/sub/new", _user);

        Assert.Equal(["Created docs/sub/new/"], _audit.Lines);
    }

    // Someone else was faster: whoever deletes from an outdated list must not appear as the one who did it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Delete_OfAMissingItem_LeavesNoEntry(bool isRecycleEnabled)
    {
        await _sut.DeleteFileAsync("/gone.txt", _user, isRecycleEnabled);

        Assert.Empty(_audit.Entries);
    }

    // ── operations that stop half way ──

    [Fact]
    public async Task PartialDeletionAndExtraction_AreRecordedAsSuch_AndStillFail()
    {
        Existing("dir", isDirectory: true);
        var failure = new IOException("in use");
        PartialChange.Mark(failure);
        _storage.Setup(s => s.DeleteAsync("dir")).ThrowsAsync(failure);
        _storage.Setup(s => s.UnzipAsync("pack.zip", "out")).ThrowsAsync(failure);

        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => _sut.DeleteFileAsync("/dir", _user, false)));
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => _sut.UnzipAsync("/pack.zip", "/out", _user)));

        Assert.Equal(["DeletedPartly docs/dir/", "ArchiveExtractedPartly docs/pack.zip -> docs/out/"], _audit.Lines);
    }
}
