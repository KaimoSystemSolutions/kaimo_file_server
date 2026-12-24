using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Services.Auditing;
using Kaimo_File_Server.Core.Storage;
using Kaimo_File_Server.Web.Components.ViewModels;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Services;

/// <summary>
/// Writes to remote storage over REST, WebDAV and between shares in the audit log. The entries carry
/// the virtual share, however it was reached.
/// </summary>
public sealed class VirtualShareAuditTests : IDisposable
{
    private readonly MountTestHarness _h = new();

    public VirtualShareAuditTests()
    {
        _h.Remote.Directories.Add("root/docs");
        _h.Remote.Files["root/a.txt"] = "hello"u8.ToArray();
        _h.Remote.Files["root/docs/b.txt"] = "12345"u8.ToArray();
    }

    public void Dispose() => _h.Dispose();

    private static MemoryStream Content() => new("new"u8.ToArray());

    [Fact]
    public async Task Adapter_RecordsEveryKindOfWrite()
    {
        await using var fs = _h.NewStandaloneAdapter();
        await fs.WriteFileAsync("new.txt", Content(), _h.User);
        await fs.WriteFileAsync("a.txt", Content(), _h.User);
        await fs.WriteFileAsync("a.txt", Content(), _h.User, DateTime.UtcNow);
        await fs.CreateDirectoryAsync("docs/sub", _h.User);
        await fs.RenameAsync("a.txt", "c.txt", _h.User);
        await fs.RenameAsync("c.txt", "docs/c.txt", _h.User);
        await fs.RenameAsync("docs", "papers", _h.User);
        await fs.DeleteFileAsync("new.txt", _h.User, isRecycleEnabled: true);
        await fs.DeleteFileAsync("papers", _h.User, isRecycleEnabled: true);

        Assert.Equal(
        [
            "Created Archiv/new.txt", "Changed Archiv/a.txt", "Changed Archiv/a.txt", "Created Archiv/docs/sub/",
            "Renamed Archiv/a.txt -> Archiv/c.txt", "Moved Archiv/c.txt -> Archiv/docs/c.txt", "Renamed Archiv/docs/ -> Archiv/papers/",
            "Deleted Archiv/new.txt", "Deleted Archiv/papers/",
        ], _h.Audit.Lines);
        Assert.All(_h.Audit.Entries, e => Assert.Equal(
            (AuditTargetType.FileOrFolder, _h.Standalone.Id.ToString(), _h.User.User.Id, "alice"),
            (e.TargetType, e.TargetId, e.ActorUserId, e.ActorName)));
    }

    [Fact]
    public async Task MountedFolder_IsRecordedUnderItsVirtualShare_WithTheActorOfTheRequest()
    {
        await using var router = _h.NewRouter();
        var fs = await router.ForPathAsync(_h.Host, "Team/Cloud/new.txt", _h.User);
        using (AuditActor.Use(new AuditActor(_h.User.User.Id, "alice", SecurityChannel.WebDav)))
            await fs.WriteFileAsync("Team/Cloud/new.txt", Content(), _h.User);

        var entry = Assert.Single(_h.Audit.Entries);
        Assert.Equal(("Cloud/new.txt", _h.Share.Id.ToString(), SecurityChannel.WebDav), (entry.TargetName, entry.TargetId, entry.Channel));
    }

    [Fact]
    public async Task Adapter_RecordsNothing_WhenNothingWasWritten()
    {
        _h.Remote.WriteFailure = new IOException("broken");
        await using var fs = _h.NewStandaloneAdapter();
        await Assert.ThrowsAsync<IOException>(() => fs.WriteFileAsync("a.txt", Content(), _h.User));
        await using var readOnly = _h.NewStandaloneAdapter(CloudAccessPermission.Read);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => readOnly.DeleteFileAsync("a.txt", _h.User, false));
        await using var other = _h.NewStandaloneAdapter();
        await other.SetModifiedAtAsync("a.txt", _h.User, DateTime.UtcNow);

        Assert.Empty(_h.Audit.Entries);
    }

    /// <summary>The lookup only names the entry, so it must neither stop the write nor ask twice.</summary>
    [Fact]
    public async Task Adapter_WritesDespiteAFailingListing_AndUsesTheListingOfTheRequest()
    {
        await using var fs = _h.NewStandaloneAdapter();
        await fs.GetMetadataAsync("a.txt", _h.User);
        await fs.WriteFileAsync("a.txt", Content(), _h.User);
        Assert.Equal(1, _h.Remote.ListCalls["root"]);

        _h.Remote.ListFailure = _ => new IOException("no listing");
        await fs.WriteFileAsync("d.txt", Content(), _h.User);

        Assert.True(_h.Remote.Files.ContainsKey("root/d.txt"));
        Assert.Equal(2, _h.Audit.Entries.Count);
    }

    [Fact]
    public async Task Transfer_FromALocalShare_RecordsEveryItem()
    {
        Directory.CreateDirectory(Path.Combine(_h.HostPath, "Plans"));
        await File.WriteAllTextAsync(Path.Combine(_h.HostPath, "Plans", "one.txt"), "1");

        var result = await _h.NewTransferService().TransferAsync(
            new BrowserShareInfo(_h.Host.Id, _h.Host.Name, BrowserShareKind.Local),
            [new FileMetadata { Name = "Plans", Path = "Plans", IsDirectory = true }],
            new BrowserShareInfo(_h.Standalone.Id, _h.Standalone.Name, BrowserShareKind.Remote, "test"), "docs", cut: false);

        Assert.True(result.Success, result.Error);
        Assert.Equal(["Created Archiv/docs/Plans/", "Created Archiv/docs/Plans/one.txt"], _h.Audit.Lines);
        Assert.Equal("alice", _h.Audit.Entries[0].ActorName);
    }

    // Some providers accept a folder that is already there; nobody created it then.
    [Fact]
    public async Task ExistingFolders_AreNotRecordedAsCreated()
    {
        _h.Remote.Directories.Add("root/docs/Plans");
        Directory.CreateDirectory(Path.Combine(_h.HostPath, "Plans", "2026"));
        await using var fs = _h.NewStandaloneAdapter();

        await fs.CreateDirectoryAsync("docs", _h.User);
        var result = await _h.NewTransferService().TransferAsync(
            new BrowserShareInfo(_h.Host.Id, _h.Host.Name, BrowserShareKind.Local),
            [new FileMetadata { Name = "Plans", Path = "Plans", IsDirectory = true }],
            new BrowserShareInfo(_h.Standalone.Id, _h.Standalone.Name, BrowserShareKind.Remote, "test"), "docs", cut: false);

        Assert.True(result.Success, result.Error);
        Assert.Equal(["Created Archiv/docs/Plans/2026/"], _h.Audit.Lines);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedDeletion_IsRecorded_OnlyWhenPartOfTheFolderIsGone(bool isPartial)
    {
        var failure = new IOException("in use");
        if (isPartial)
            PartialChange.Mark(failure);
        _h.Remote.DeleteFailure = failure;
        await using var fs = _h.NewStandaloneAdapter();

        await Assert.ThrowsAsync<IOException>(() => fs.DeleteFileAsync("docs", _h.User, isRecycleEnabled: false));

        Assert.Equal(isPartial ? ["DeletedPartly Archiv/docs/"] : [], _h.Audit.Lines);
    }
}
