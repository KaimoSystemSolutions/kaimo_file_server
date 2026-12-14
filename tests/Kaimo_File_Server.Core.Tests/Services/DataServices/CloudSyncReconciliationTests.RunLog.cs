using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Core.Tests.Services.Sync;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Services.DataServices;

// The engine reports exactly what it changed to the run recorder, only on success.
public sealed partial class CloudSyncReconciliationTests
{
    private static async Task<(InMemorySyncRunStore Store, SyncManifest? Manifest)> SyncRecordedAsync(
        InMemoryRemote remote,
        InMemoryFileService local,
        SyncMode mode,
        bool deletions = false,
        SyncManifest? previous = null,
        List<SyncFailure>? failures = null)
    {
        var store = new InMemorySyncRunStore();
        // As in CloudSyncExecutionService: the baseline only when deletions propagate (two-way).
        var recorder = new SyncRunRecorder(store, new SyncRun { SyncDefinitionId = Guid.NewGuid() },
            deletions && mode == SyncMode.TwoWay ? previous : null);
        var options = new CloudSyncTransferOptions(new CloudSyncAdvancedSettings { SyncDeletions = deletions })
        {
            Recorder = recorder
        };
        var manifest = await ((ICloudConnection)remote).SyncAsync(
            local, User, RemoteRoot, LocalRoot, mode, options, previous, failures: failures);
        await recorder.CompleteAsync(SyncRunStatus.Succeeded, failures: failures);
        return (store, manifest);
    }

    private static (SyncRunAction, SyncRunDirection?, string)[] Rows(InMemorySyncRunStore store)
        => store.Items.Select(i => (i.Action, i.Direction, i.Path)).OrderBy(r => r.Path).ToArray();

    [Theory]
    [InlineData(SyncMode.Push)]
    [InlineData(SyncMode.TwoWay)]
    public async Task RunLog_NewLocalFile_IsCreatedToRemote(SyncMode mode)
    {
        var remote = new InMemoryRemote();
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "12345", Time(10));

        var (store, _) = await SyncRecordedAsync(remote, local, mode);

        var row = Assert.Single(store.Items);
        Assert.Equal((SyncRunAction.Created, SyncRunDirection.ToRemote, "a.txt"), (row.Action, row.Direction, row.Path));
        Assert.Equal(5, row.SizeAfter);
        Assert.Equal(Time(10), row.ModifiedAfterUtc);
        Assert.Equal(5, store.CompletedRuns.Single().BytesUploaded);
    }

    [Theory]
    [InlineData(SyncMode.Push)]
    [InlineData(SyncMode.TwoWay)]
    public async Task RunLog_NewLocalFolder_IsCreatedWithItsChildren(SyncMode mode)
    {
        var remote = new InMemoryRemote();
        var local = new InMemoryFileService();
        local.PutDir("dir");
        local.PutDir("dir/sub");
        local.PutFile("dir/sub/x.txt", "x", Time(10));

        var (store, _) = await SyncRecordedAsync(remote, local, mode);

        Assert.Equal(
        [
            (SyncRunAction.Created, SyncRunDirection.ToRemote, "dir"),
            (SyncRunAction.Created, SyncRunDirection.ToRemote, "dir/sub"),
            (SyncRunAction.Created, SyncRunDirection.ToRemote, "dir/sub/x.txt")
        ], Rows(store));
        Assert.True(store.Items.Single(i => i.Path == "dir").IsDirectory);
    }

    [Theory]
    [InlineData(SyncMode.Pull)]
    [InlineData(SyncMode.TwoWay)]
    public async Task RunLog_NewRemoteItems_AreCreatedToLocal(SyncMode mode)
    {
        var remote = new InMemoryRemote();
        remote.PutDir("/dir");
        remote.PutFile("/dir/x.txt", "xyz", Time(10));
        var local = new InMemoryFileService();

        var (store, _) = await SyncRecordedAsync(remote, local, mode);

        Assert.Equal(
        [
            (SyncRunAction.Created, SyncRunDirection.ToLocal, "dir"),
            (SyncRunAction.Created, SyncRunDirection.ToLocal, "dir/x.txt")
        ], Rows(store));
        Assert.Equal(3, store.CompletedRuns.Single().BytesDownloaded);
    }

    [Fact]
    public async Task RunLog_PushIgnoresRemoteOnlyItems()
    {
        var remote = new InMemoryRemote();
        remote.PutFile("/remote.txt", "r", Time(10));

        var (store, _) = await SyncRecordedAsync(remote, new InMemoryFileService(), SyncMode.Push);

        Assert.Empty(store.Items);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunLog_PullMirror_LocalOnlyItemIsDeletedOnlyWithDeletePropagation(bool deletions)
    {
        var remote = new InMemoryRemote();
        var local = new InMemoryFileService();
        local.PutFile("stale.txt", "s", Time(10));

        var (store, _) = await SyncRecordedAsync(remote, local, SyncMode.Pull, deletions);

        if (deletions)
            Assert.Equal([(SyncRunAction.Deleted, SyncRunDirection.ToLocal, "stale.txt")], Rows(store));
        else
            Assert.Empty(store.Items);
    }

    [Fact]
    public async Task RunLog_TwoWayWithDeletions_RecordsDeletesOnBothSides()
    {
        var remote = new InMemoryRemote();
        remote.PutFile("/a.txt", "a", Time(10));
        remote.PutFile("/b.txt", "bb", Time(10));
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "a", Time(10));
        local.PutFile("b.txt", "bb", Time(10));
        var (_, baseline) = await SyncRecordedAsync(remote, local, SyncMode.TwoWay, deletions: true);

        remote.RemoveFile("/a.txt");
        local.RemoveFile("b.txt");
        var (store, _) = await SyncRecordedAsync(remote, local, SyncMode.TwoWay, deletions: true, previous: baseline);

        Assert.Equal(
        [
            (SyncRunAction.Deleted, SyncRunDirection.ToLocal, "a.txt"),
            (SyncRunAction.Deleted, SyncRunDirection.ToRemote, "b.txt")
        ], Rows(store));
        var run = store.CompletedRuns.Single();
        Assert.Equal((1, 1), (run.DeletedLocal, run.DeletedRemote));
        Assert.Equal(1, store.Items.Single(i => i.Path == "a.txt").SizeBefore);
    }

    [Fact]
    public async Task RunLog_TwoWayWithoutDeletions_RestoresInsteadOfDeleting()
    {
        var remote = new InMemoryRemote();
        remote.PutFile("/a.txt", "a", Time(10));
        var local = new InMemoryFileService();

        var (store, _) = await SyncRecordedAsync(remote, local, SyncMode.TwoWay);

        Assert.Equal([(SyncRunAction.Created, SyncRunDirection.ToLocal, "a.txt")], Rows(store));
    }

    [Theory]
    [InlineData(SyncMode.TwoWay, 20, 10, SyncRunDirection.ToRemote)]
    [InlineData(SyncMode.Push, 20, 10, SyncRunDirection.ToRemote)]
    [InlineData(SyncMode.TwoWay, 10, 20, SyncRunDirection.ToLocal)]
    [InlineData(SyncMode.Pull, 10, 20, SyncRunDirection.ToLocal)]
    public async Task RunLog_NewerCopy_IsChangedWithBeforeAndAfter(
        SyncMode mode, int localMinute, int remoteMinute, SyncRunDirection direction)
    {
        var remote = new InMemoryRemote();
        remote.PutFile("/a.txt", "remote", Time(remoteMinute));
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "local-longer", Time(localMinute));

        var (store, _) = await SyncRecordedAsync(remote, local, mode);

        var row = Assert.Single(store.Items);
        Assert.Equal((SyncRunAction.Changed, direction), (row.Action, row.Direction));
        bool toRemote = direction == SyncRunDirection.ToRemote;
        Assert.Equal(toRemote ? 6 : 12, row.SizeBefore);
        Assert.Equal(toRemote ? 12 : 6, row.SizeAfter);
        Assert.Equal(Time(toRemote ? remoteMinute : localMinute), row.ModifiedBeforeUtc);
        Assert.Equal(Time(toRemote ? localMinute : remoteMinute), row.ModifiedAfterUtc);
    }

    [Theory]
    [InlineData(SyncMode.Push, 10, 20)]
    [InlineData(SyncMode.Pull, 20, 10)]
    public async Task RunLog_NewerCopyAgainstTheMode_RecordsNothing(SyncMode mode, int localMinute, int remoteMinute)
    {
        var remote = new InMemoryRemote();
        remote.PutFile("/a.txt", "remote", Time(remoteMinute));
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "local-longer", Time(localMinute));

        var (store, _) = await SyncRecordedAsync(remote, local, mode);

        Assert.Empty(store.Items);
    }

    [Theory]
    [InlineData(SyncMode.Pull)]
    [InlineData(SyncMode.Push)]
    [InlineData(SyncMode.TwoWay)]
    public async Task RunLog_UnchangedTree_RecordsNothing(SyncMode mode)
    {
        var remote = new InMemoryRemote();
        remote.PutDir("/dir");
        remote.PutFile("/dir/a.txt", "same", Time(10));
        var local = new InMemoryFileService();
        local.PutDir("dir");
        local.PutFile("dir/a.txt", "same", Time(10));

        var (store, _) = await SyncRecordedAsync(remote, local, mode);

        Assert.Empty(store.Items);
        Assert.Equal(0, store.CompletedRuns.Single().TotalChanges);
    }

    [Fact]
    public async Task RunLog_LocalRenameWithDeletions_IsAGuessedMove()
    {
        var remote = new InMemoryRemote();
        remote.PutFile("/old.txt", "abc", Time(10));
        var local = new InMemoryFileService();
        local.PutFile("old.txt", "abc", Time(10));
        var (_, baseline) = await SyncRecordedAsync(remote, local, SyncMode.TwoWay, deletions: true);

        local.RemoveFile("old.txt");
        local.PutFile("new.txt", "abc", Time(10));
        var (store, _) = await SyncRecordedAsync(remote, local, SyncMode.TwoWay, deletions: true, previous: baseline);

        var moved = Assert.Single(store.Items);
        Assert.Equal((SyncRunAction.Moved, "new.txt", "old.txt"), (moved.Action, moved.Path, moved.OldPath));
        Assert.Equal(1, store.CompletedRuns.Single().MovedGuessed);
    }

    [Fact]
    public async Task RunLog_LocalCutAndPaste_WithANewModificationTime_IsAGuessedMove()
    {
        var remote = new InMemoryRemote();
        remote.PutFile("/a.txt", "abc", Time(10));
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "abc", Time(10));
        local.PutDir("sub");
        var (_, baseline) = await SyncRecordedAsync(remote, local, SyncMode.TwoWay, deletions: true);

        local.RemoveFile("a.txt");
        local.PutFile("sub/a.txt", "abc", Time(45));
        var (store, _) = await SyncRecordedAsync(remote, local, SyncMode.TwoWay, deletions: true, previous: baseline);

        var moved = Assert.Single(store.Items);
        Assert.Equal((SyncRunAction.Moved, "sub/a.txt", "a.txt"), (moved.Action, moved.Path, moved.OldPath));
        var run = store.CompletedRuns.Single();
        Assert.Equal((1, 0, 0), (run.MovedGuessed, run.CreatedToRemote, run.DeletedRemote));
    }

    [Fact]
    public async Task RunLog_RemoteFolderMoveWithDeletions_IsOneFolderMove()
    {
        var remote = new InMemoryRemote();
        remote.PutDir("/Fotos");
        remote.PutFile("/Fotos/a.jpg", "a", Time(10));
        remote.PutFile("/Fotos/b.jpg", "bb", Time(10));
        var local = new InMemoryFileService();
        var (_, baseline) = await SyncRecordedAsync(remote, local, SyncMode.TwoWay, deletions: true);

        await ((ICloudConnection)remote).DeleteAsync("/Fotos", isDirectory: true);
        remote.PutDir("/Archiv");
        remote.PutFile("/Archiv/a.jpg", "a", Time(10));
        remote.PutFile("/Archiv/b.jpg", "bb", Time(10));
        var (store, _) = await SyncRecordedAsync(remote, local, SyncMode.TwoWay, deletions: true, previous: baseline);

        var folder = Assert.Single(store.Items, i => i.IsDirectory);
        Assert.Equal((SyncRunAction.Moved, "Archiv", "Fotos", 2), (folder.Action, folder.Path, folder.OldPath, folder.ChildCount!.Value));
        Assert.All(store.Items, i => Assert.Equal(SyncRunAction.Moved, i.Action));
        Assert.Equal(3, store.Items.Count);
    }

    [Fact]
    public async Task RunLog_FailedUpload_IsAFailureNotACreate()
    {
        var remote = new InMemoryRemote();
        remote.HardFailUploads.Add("a.txt");
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "a", Time(10));
        var failures = new List<SyncFailure>();

        var (store, _) = await SyncRecordedAsync(remote, local, SyncMode.Push, failures: failures);

        var row = Assert.Single(store.Items);
        Assert.Equal((SyncRunAction.Failed, SyncFailureOperation.Upload), (row.Action, row.FailureOperation!.Value));
        var run = store.CompletedRuns.Single();
        Assert.Equal((0, 1), (run.CreatedToRemote, run.FailureCount));
    }

    // Remote-side failures name the remote path; the history tree needs the local one.

    [Fact]
    public async Task RunLog_FailedRemoteDelete_CarriesTheLocalPath()
    {
        var remote = new InMemoryRemote();
        remote.PutFile("/a.txt", "a", Time(10));
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "a", Time(10));
        var (_, baseline) = await SyncRecordedAsync(remote, local, SyncMode.TwoWay, deletions: true);
        local.RemoveFile("a.txt");
        remote.HardFailDeletes.Add("a.txt");
        var failures = new List<SyncFailure>();

        await SyncRecordedAsync(remote, local, SyncMode.TwoWay, deletions: true, previous: baseline, failures: failures);

        var failure = Assert.Single(failures);
        Assert.Equal(SyncFailureOperation.Delete, failure.Operation);
        Assert.Equal("a.txt", ShareRelativePath.Normalize(failure.LocalPath));
    }

    [Fact]
    public async Task RunLog_FailedRemoteFolderCreation_CarriesTheLocalPath()
    {
        var remote = new InMemoryRemote();
        remote.HardFailCreateDirs.Add("dir");
        var local = new InMemoryFileService();
        local.PutDir("dir");
        var failures = new List<SyncFailure>();

        await SyncRecordedAsync(remote, local, SyncMode.Push, failures: failures);

        var failure = Assert.Single(failures);
        Assert.Equal(SyncFailureOperation.CreateDirectory, failure.Operation);
        Assert.Equal("dir", ShareRelativePath.Normalize(failure.LocalPath));
    }

    [Fact]
    public async Task RunLog_RemoteNameCollision_CarriesTheLocalFolder()
    {
        var remote = new InMemoryRemote();
        remote.PutDir("/sub");
        remote.PutFile("/sub/a:b.txt", "renamed", Time(10));
        remote.PutFile("/sub/a_b.txt", "exact", Time(10));
        var local = new InMemoryFileService();
        var failures = new List<SyncFailure>();

        await SyncRecordedAsync(remote, local, SyncMode.Pull, failures: failures);

        Assert.Equal("sub/a:b.txt", ShareRelativePath.Normalize(Assert.Single(failures).LocalPath));
    }
}
