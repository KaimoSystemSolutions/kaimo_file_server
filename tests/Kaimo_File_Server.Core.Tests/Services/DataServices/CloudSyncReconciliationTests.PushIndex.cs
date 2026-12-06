using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Services.CloudSync;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Services.DataServices;

/// <summary>
/// Push runs with the index of the previous run: a folder whose local entries all match the
/// index is not listed remotely, so an unchanged tree costs no remote round-trip.
/// </summary>
public sealed partial class CloudSyncReconciliationTests
{
    private static CloudSyncTransferOptions PushOptions(CloudSyncAdvancedSettings? settings = null)
        => new(settings ?? new CloudSyncAdvancedSettings());

    private static Task<SyncManifest?> PushAsync(
        InMemoryRemote remote, InMemoryFileService local, SyncManifest? index,
        CloudSyncTransferOptions? options = null, List<SyncFailure>? failures = null)
        => ((ICloudConnection)remote).SyncAsync(
            local, User, RemoteRoot, LocalRoot, SyncMode.Push, options ?? PushOptions(),
            previousManifest: index, reportProgress: null, failures: failures);

    private static (InMemoryRemote Remote, InMemoryFileService Local) PushTree()
    {
        var remote = new InMemoryRemote();
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "aaa", Time(10));
        local.PutDir("sub", Time(10));
        local.PutFile("sub/b.txt", "bbb", Time(10));
        local.PutDir("sub/deep", Time(10));
        local.PutFile("sub/deep/c.txt", "ccc", Time(10));
        return (remote, local);
    }

    [Fact]
    public async Task Push_RecordsSizeAndTimeOfEveryPushedFile()
    {
        var (remote, local) = PushTree();

        var index = await PushAsync(remote, local, index: null);

        Assert.True(index!.IsUnchangedFile("/a.txt", 3, Time(10)));
        Assert.True(index.IsUnchangedFile("/sub/deep/c.txt", 3, Time(10)));
        Assert.Contains("/sub/deep", index.Paths);
    }

    [Fact]
    public async Task Push_WithIndex_UnchangedTree_ListsOnlyTheRemoteRootAndKeepsTheIndex()
    {
        var (remote, local) = PushTree();
        var index = await PushAsync(remote, local, index: null);
        remote.ListCalls.Clear();

        var next = await PushAsync(remote, local, index);

        // The root is still listed once, so a broken target or login fails the run at once.
        Assert.Equal([""], remote.ListCalls.Keys);
        Assert.Equal(index!.Paths.Order(), next!.Paths.Order());
        Assert.True(next.IsUnchangedFile("/sub/deep/c.txt", 3, Time(10)));
    }

    [Fact]
    public async Task Push_WithIndex_ChangedFile_ListsOnlyItsFolderAndUploadsIt()
    {
        var (remote, local) = PushTree();
        var index = await PushAsync(remote, local, index: null);
        remote.ListCalls.Clear();
        local.PutFile("sub/deep/c.txt", "changed", Time(20));

        var next = await PushAsync(remote, local, index);

        Assert.Equal("changed", remote.ReadText("/sub/deep/c.txt"));
        Assert.Equal(["", "sub/deep"], remote.ListCalls.Keys.Order());
        Assert.True(next!.IsUnchangedFile("/sub/deep/c.txt", 7, Time(20)));
    }

    [Fact]
    public async Task Push_WithIndex_ChangedFolder_IsListedLocallyOnlyOnce()
    {
        var (remote, local) = PushTree();
        var index = await PushAsync(remote, local, index: null);
        local.PutFile("sub/deep/c.txt", "changed", Time(20));
        local.ListCalls.Clear();

        await PushAsync(remote, local, index);

        Assert.Equal(["", "sub", "sub/deep"], local.ListCalls.Order());
    }

    [Fact]
    public async Task Push_WithIndex_SweepsAbandonedUploadsOnlyInChangedFolders()
    {
        // Housekeeping only: unchanged folders are swept by the periodic full run instead.
        var (remote, local) = PushTree();
        var index = await PushAsync(remote, local, index: null);
        local.AbandonedUploadSweeps.Clear();
        local.PutFile("sub/deep/c.txt", "changed", Time(20));

        await PushAsync(remote, local, index);
        Assert.Equal(["sub/deep"], local.AbandonedUploadSweeps);

        local.AbandonedUploadSweeps.Clear();
        await PushAsync(remote, local, index: null);
        Assert.Equal(["", "sub", "sub/deep"], local.AbandonedUploadSweeps.Order());
    }

    [Fact]
    public async Task Push_WithIndex_NewFolder_IsUploaded()
    {
        var (remote, local) = PushTree();
        var index = await PushAsync(remote, local, index: null);
        local.PutDir("sub/new", Time(20));
        local.PutFile("sub/new/d.txt", "ddd", Time(20));

        var next = await PushAsync(remote, local, index);

        Assert.Equal("ddd", remote.ReadText("/sub/new/d.txt"));
        Assert.True(next!.IsUnchangedFile("/sub/new/d.txt", 3, Time(20)));
    }

    [Fact]
    public async Task Push_WithIndex_NewerRemoteCopy_IsStillNotOverwritten()
    {
        // A changed folder is reconciled exactly like a full run: newer remote copies win.
        var (remote, local) = PushTree();
        var index = await PushAsync(remote, local, index: null);
        local.PutFile("a.txt", "local", Time(20));
        remote.PutFile("/a.txt", "remote", Time(30));

        await PushAsync(remote, local, index);

        Assert.Equal("remote", remote.ReadText("/a.txt"));
    }

    [Fact]
    public async Task Push_WithIndex_FailedUploadIsRetriedOnTheNextRun()
    {
        var (remote, local) = PushTree();
        remote.HardFailUploads.Add("sub/b.txt");
        var index = await PushAsync(remote, local, index: null, failures: []);
        Assert.False(index!.IsUnchangedFile("/sub/b.txt", 3, Time(10)));
        remote.HardFailUploads.Clear();

        await PushAsync(remote, local, index);

        Assert.Equal("bbb", remote.ReadText("/sub/b.txt"));
    }

    [Fact]
    public async Task Push_WithIndex_SkippedFilesDoNotForceARemoteListing()
    {
        var options = PushOptions(new CloudSyncAdvancedSettings { ExcludedExtensions = new HashSet<string> { ".tmp" } });
        var (remote, local) = PushTree();
        local.PutFile("sub/scratch.tmp", "tmp", Time(10));
        var index = await PushAsync(remote, local, index: null, options);
        remote.ListCalls.Clear();

        await PushAsync(remote, local, index, options);

        Assert.Equal([""], remote.ListCalls.Keys);
        Assert.False(remote.HasFile("/sub/scratch.tmp"));
    }

    [Fact]
    public async Task Push_WithIndex_FolderDeletedRemotely_IsUploadedAgainWithItsNewFile()
    {
        // The index still vouches for sub/deep; its live listing then finds it gone remotely.
        var (remote, local) = PushTree();
        var index = await PushAsync(remote, local, index: null);
        remote.MissingDirsThrow = true;
        await remote.DeleteAsync("/sub/deep", isDirectory: true);
        local.PutFile("sub/deep/new.txt", "new", Time(20));
        var failures = new List<SyncFailure>();

        var next = await PushAsync(remote, local, index, failures: failures);

        Assert.Empty(failures);
        Assert.Equal("new", remote.ReadText("/sub/deep/new.txt"));
        Assert.Equal("ccc", remote.ReadText("/sub/deep/c.txt"));
        Assert.True(next!.IsUnchangedFile("/sub/deep/new.txt", 3, Time(20)));
        Assert.Contains("/sub/deep", next.Paths);
    }

    [Fact]
    public async Task Push_WithIndex_UnreachableRemoteRoot_FailsTheRun()
    {
        // Nothing changed locally, but a broken target or login must still surface.
        var (remote, local) = PushTree();
        var index = await PushAsync(remote, local, index: null);
        remote.HardFailLists.Add("");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => PushAsync(remote, local, index));
    }

    [Fact]
    public async Task Push_NestedFolderWhoseRemoteCreateFailed_IsNotIndexed()
    {
        // Otherwise the next indexed run would trust a remote folder that does not exist.
        var (remote, local) = PushTree();
        remote.HardFailCreateDirs.Add("sub/deep");

        var index = await PushAsync(remote, local, index: null, failures: []);

        Assert.DoesNotContain("/sub/deep", index!.Paths);
    }

    [Theory]
    [InlineData(SyncMode.Push)]
    [InlineData(SyncMode.TwoWay)]
    public async Task NewFolderTree_IsUploadedInOneRun_WhenTheRemoteRejectsExistingFolders(SyncMode mode)
    {
        // SFTP and WebDAV fail a mkdir of an existing folder; each folder must be created once.
        var (remote, local) = PushTree();
        remote.RejectExistingDirs = true;
        var failures = new List<SyncFailure>();

        var manifest = await ((ICloudConnection)remote).SyncAsync(
            local, User, RemoteRoot, LocalRoot, mode, PushOptions(),
            previousManifest: null, reportProgress: null, failures: failures);

        Assert.Empty(failures);
        Assert.Equal("ccc", remote.ReadText("/sub/deep/c.txt"));
        Assert.Equal(2, remote.CreateDirCalls); // sub, sub/deep
        Assert.Contains("/sub/deep", manifest!.Paths);
    }

    [Fact]
    public async Task NewFolder_WhoseRemoteCreateFails_IsNotInTheManifest()
    {
        var (remote, local) = PushTree();
        remote.HardFailCreateDirs.Add("sub");

        var manifest = await PushAsync(remote, local, index: null, failures: []);

        Assert.DoesNotContain("/sub", manifest!.Paths);
        Assert.False(remote.HasFile("/sub/b.txt"));
    }

    [Fact]
    public async Task PullAndTwoWay_RecordNoFileIndex()
    {
        var remote = new InMemoryRemote();
        remote.PutFile("/a.txt", "aaa", Time(10));
        var local = new InMemoryFileService();

        var pulled = await ((ICloudConnection)remote).SyncAsync(
            local, User, RemoteRoot, LocalRoot, SyncMode.Pull, PushOptions(), previousManifest: null);
        var twoWay = await ((ICloudConnection)remote).SyncAsync(
            local, User, RemoteRoot, LocalRoot, SyncMode.TwoWay, PushOptions(), previousManifest: null);

        Assert.Empty(pulled!.Files);
        Assert.Empty(twoWay!.Files);
    }
}
