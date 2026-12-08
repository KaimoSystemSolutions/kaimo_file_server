using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Services.CloudSync;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Services.DataServices;

/// <summary>
/// Push with the mirror on (<see cref="CloudSyncAdvancedSettings.PushMirror"/>) mirrors the local tree: whatever exists only remotely is
/// deleted there, after every upload of the run. An indexed push notices local deletions in
/// otherwise unchanged folders, a failed deletion is retried on the next run, and a run that
/// would delete most of the remote deletes nothing (mass-deletion guard).
/// </summary>
public sealed partial class CloudSyncReconciliationTests
{
    private static CloudSyncTransferOptions MirrorOptions(int knownFiles = 0)
        => new(new CloudSyncAdvancedSettings { PushMirror = true }) { PushMirrorKnownFiles = knownFiles };

    /// <summary>A pushed tree plus <paramref name="extra"/> unrelated files, so the guard stays quiet.</summary>
    private static (InMemoryRemote Remote, InMemoryFileService Local) MirrorTree(int extra = 20)
    {
        var (remote, local) = PushTree();
        local.PutDir("bulk", Time(10));
        for (int i = 0; i < extra; i++)
            local.PutFile($"bulk/f{i}.txt", "x", Time(10));
        return (remote, local);
    }

    [Fact]
    public async Task Push_Mirror_DeletesRemoteOnlyFilesAndFolders()
    {
        var (remote, local) = MirrorTree();
        remote.PutFile("/stray.txt", "s", Time(5));
        remote.PutDir("/old", Time(5));
        remote.PutFile("/old/x.txt", "x", Time(5));
        var failures = new List<SyncFailure>();

        var manifest = await PushAsync(remote, local, index: null, MirrorOptions(), failures);

        Assert.Empty(failures);
        Assert.False(remote.HasFile("/stray.txt"));
        Assert.False(remote.HasFile("/old/x.txt"));
        Assert.False(remote.HasDir("/old"));
        Assert.Equal("aaa", remote.ReadText("/a.txt"));
        Assert.DoesNotContain("/stray.txt", manifest!.Paths);
        Assert.DoesNotContain("/old", manifest.Paths);
    }

    [Fact]
    public async Task Push_WithoutMirror_KeepsRemoteOnlyItems()
    {
        var (remote, local) = MirrorTree();
        remote.PutFile("/stray.txt", "s", Time(5));

        await PushAsync(remote, local, index: null);

        Assert.True(remote.HasFile("/stray.txt"));
    }

    [Fact]
    public async Task Push_Mirror_ExcludedRemoteFile_IsKept()
    {
        // Skip rules hide a file from the sync on both sides; the mirror must not delete it.
        var (remote, local) = MirrorTree();
        remote.PutFile("/keep.iso", "big", Time(5));
        var settings = new CloudSyncAdvancedSettings { PushMirror = true, ExcludedExtensions = [".iso"] };

        await PushAsync(remote, local, index: null, new CloudSyncTransferOptions(settings));

        Assert.True(remote.HasFile("/keep.iso"));
    }

    [Fact]
    public async Task Push_Mirror_WithIndex_LocallyDeletedFile_IsDeletedRemotelyListingOnlyItsFolder()
    {
        var (remote, local) = MirrorTree();
        var index = await PushAsync(remote, local, index: null, MirrorOptions());
        remote.ListCalls.Clear();
        local.RemoveFile("sub/b.txt");

        var next = await PushAsync(remote, local, index, MirrorOptions(index!.Files.Count));

        Assert.False(remote.HasFile("/sub/b.txt"));
        Assert.Equal(["", "sub"], remote.ListCalls.Keys.Order());
        Assert.DoesNotContain("/sub/b.txt", next!.Paths);
        Assert.True(remote.HasFile("/sub/deep/c.txt"));
    }

    [Fact]
    public async Task Push_Mirror_WithIndex_LocallyDeletedFolder_IsDeletedRemotely()
    {
        var (remote, local) = MirrorTree();
        var index = await PushAsync(remote, local, index: null, MirrorOptions());
        local.RemoveDir("sub/deep");

        var next = await PushAsync(remote, local, index, MirrorOptions(index!.Files.Count));

        Assert.False(remote.HasFile("/sub/deep/c.txt"));
        Assert.DoesNotContain("/sub/deep", next!.Paths);
    }

    [Fact]
    public async Task Push_WithIndex_WithoutMirror_LocalDeletionStillSkipsTheRemoteListing()
    {
        // Without the mirror a local deletion needs no remote action, so the index keeps its speed.
        var (remote, local) = MirrorTree();
        var index = await PushAsync(remote, local, index: null);
        remote.ListCalls.Clear();
        local.RemoveFile("sub/b.txt");

        await PushAsync(remote, local, index);

        Assert.Equal([""], remote.ListCalls.Keys);
        Assert.True(remote.HasFile("/sub/b.txt"));
    }

    [Fact]
    public async Task Push_Mirror_DeletesOnlyAfterEveryUpload()
    {
        // A file moved locally reaches its new place before the old copy disappears.
        var (remote, local) = MirrorTree();
        var index = await PushAsync(remote, local, index: null, MirrorOptions());
        remote.Writes.Clear();
        local.RemoveFile("a.txt");
        local.PutFile("sub/deep/moved.txt", "aaa", Time(20));

        await PushAsync(remote, local, index, MirrorOptions(index!.Files.Count));

        Assert.Equal(["upload:sub/deep/moved.txt", "delete:a.txt"], remote.Writes);
    }

    [Fact]
    public async Task Push_Mirror_FailedDelete_StaysInTheIndexAndIsRetriedNextRun()
    {
        var (remote, local) = MirrorTree();
        var index = await PushAsync(remote, local, index: null, MirrorOptions());
        local.RemoveFile("sub/b.txt");
        remote.HardFailDeletes.Add("sub/b.txt");
        var failures = new List<SyncFailure>();

        var next = await PushAsync(remote, local, index, MirrorOptions(index!.Files.Count), failures);

        Assert.Contains(failures, f => f.Operation == SyncFailureOperation.Delete);
        Assert.Contains("/sub/b.txt", next!.Paths);
        Assert.True(remote.HasFile("/sub/b.txt"));

        remote.HardFailDeletes.Clear();
        var retried = await PushAsync(remote, local, next, MirrorOptions(index.Files.Count));

        Assert.False(remote.HasFile("/sub/b.txt"));
        Assert.DoesNotContain("/sub/b.txt", retried!.Paths);
    }

    [Fact]
    public async Task Push_Mirror_GuardTrips_WhenMostOfTheRemoteWouldBeDeleted()
    {
        // E.g. the local share is suddenly empty because a mount is missing.
        var (remote, local) = MirrorTree(extra: 30);
        var index = await PushAsync(remote, local, index: null, MirrorOptions());
        local.RemoveDir("bulk");
        local.RemoveDir("sub");
        local.RemoveFile("a.txt");
        var failures = new List<SyncFailure>();

        var next = await PushAsync(remote, local, index, MirrorOptions(index!.Files.Count), failures);

        Assert.True(remote.HasFile("/bulk/f0.txt"));
        Assert.True(remote.HasFile("/a.txt"));
        Assert.DoesNotContain(remote.Writes, write => write.StartsWith("delete:"));
        Assert.Single(failures, f => f.Operation == SyncFailureOperation.Delete);
        // Kept in the index, so every later run checks again instead of forgetting the deletions.
        Assert.Contains("/bulk", next!.Paths);
        Assert.Contains("/a.txt", next.Paths);
    }

    [Fact]
    public async Task Push_Mirror_GuardCountsTheFilesInsideARemoteOnlyFolder()
    {
        // A wrong remote folder full of other data: one folder, but many files.
        var (remote, local) = MirrorTree(extra: 0);
        remote.PutDir("/foreign", Time(5));
        for (int i = 0; i < 25; i++)
            remote.PutFile($"/foreign/g{i}.txt", "g", Time(5));
        var failures = new List<SyncFailure>();

        await PushAsync(remote, local, index: null, MirrorOptions(), failures);

        Assert.True(remote.HasFile("/foreign/g0.txt"));
        Assert.Single(failures, f => f.Operation == SyncFailureOperation.Delete);
    }

    [Fact]
    public async Task Push_Mirror_GuardStaysQuiet_BelowTheMinimumCount()
    {
        // Small trees: deleting everything of a handful of files is no mass deletion.
        var (remote, local) = PushTree();
        var index = await PushAsync(remote, local, index: null, MirrorOptions());
        local.RemoveDir("sub");
        local.RemoveFile("a.txt");
        var failures = new List<SyncFailure>();

        await PushAsync(remote, local, index, MirrorOptions(index!.Files.Count), failures);

        Assert.Empty(failures);
        Assert.False(remote.HasFile("/a.txt"));
        Assert.False(remote.HasFile("/sub/deep/c.txt"));
    }

    [Fact]
    public async Task Push_Mirror_GuardMeasuresAgainstAllKnownFiles_NotOnlyTheListedFolders()
    {
        // 25 of 125 known files: a normal clean-up, even though the index lists only one folder.
        var (remote, local) = MirrorTree(extra: 25);
        local.PutDir("other", Time(10));
        for (int i = 0; i < 100; i++)
            local.PutFile($"other/o{i}.txt", "o", Time(10));
        var index = await PushAsync(remote, local, index: null, MirrorOptions());
        for (int i = 0; i < 25; i++)
            local.RemoveFile($"bulk/f{i}.txt");
        var failures = new List<SyncFailure>();

        await PushAsync(remote, local, index, MirrorOptions(index!.Files.Count), failures);

        Assert.Empty(failures);
        Assert.False(remote.HasFile("/bulk/f0.txt"));
    }

    [Fact]
    public async Task Push_Mirror_AnItemThatExistsLocallyWhenDeletionsRun_IsKeptRemotely()
    {
        // Created locally after its folder was listed (or hidden from the listing): not a deletion.
        var (remote, local) = MirrorTree();
        remote.PutFile("/late.txt", "r", Time(5));
        local.AfterList = dir =>
        {
            if (dir.Length == 0)
                local.PutFile("late.txt", "l", Time(20));
        };
        var failures = new List<SyncFailure>();

        await PushAsync(remote, local, index: null, MirrorOptions(), failures);

        Assert.Empty(failures);
        Assert.True(remote.HasFile("/late.txt"));
    }

    [Fact]
    public async Task Push_Mirror_DeletingFromAFolder_GivesTheRemoteFolderTheLocalTimeAgain()
    {
        // Deletions run after the walk stamped the folders, and moving a child moves the folder's
        // time: the folder is stamped again once its deletions are done (as rsync -t would).
        var (remote, local) = MirrorTree();
        await PushAsync(remote, local, index: null, MirrorOptions());
        remote.PutFile("/sub/stray.txt", "s", Time(5));
        remote.PutFile("/root-stray.txt", "s", Time(5));
        remote.DirStamps.Clear();

        // Nothing changed locally, so only the deletions touch "sub" on this run.
        await PushAsync(remote, local, index: null, MirrorOptions());

        Assert.False(remote.HasFile("/sub/stray.txt"));
        Assert.Equal(Time(10), remote.DirStamps["sub"]);
        Assert.False(remote.DirStamps.ContainsKey("")); // the sync root itself is never stamped
    }
}
