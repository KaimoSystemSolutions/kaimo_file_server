using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Services.CloudSync;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Services.DataServices;

/// <summary>
/// A server that ignores the time sent with an upload lists the file with its own time. The sync remembers that time, so the uploaded file does not look changed remotely.
/// </summary>
public sealed partial class CloudSyncReconciliationTests
{
    /// <summary>One two-way run; the manifest passes through its JSON, as between two real runs.</summary>
    private static async Task<SyncManifest> RunTwoWayAsync(
        InMemoryRemote remote, InMemoryFileService local, SyncManifest? previous, bool syncDeletions = false)
        => SyncManifest.Deserialize((await ((ICloudConnection)remote).SyncAsync(
            local, User, RemoteRoot, LocalRoot, SyncMode.TwoWay,
            new CloudSyncTransferOptions(new CloudSyncAdvancedSettings { SyncDeletions = syncDeletions }),
            previousManifest: previous))!.Serialize())!;

    [Theory]
    [InlineData(40, false)]
    [InlineData(40, true)]
    [InlineData(5, false)] // Server clock behind: without the remembered time every run would upload again.
    public async Task TwoWay_ServerKeepsItsOwnTime_LaterRunsTransferNothing(int serverMinute, bool syncDeletions)
    {
        var remote = new InMemoryRemote { ServerTime = Time(serverMinute) };
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "content", Time(10));
        local.PutDir("sub");
        local.PutFile("sub/b.txt", "nested", Time(11));

        SyncManifest? manifest = null;
        for (int run = 0; run < 3; run++)
            manifest = await RunTwoWayAsync(remote, local, manifest, syncDeletions);

        Assert.Equal(0, remote.DownloadAttempts);
        Assert.Equal(["upload:a.txt", "upload:sub/b.txt"], remote.Writes.Order());
        Assert.Equal(Time(10), local.GetModified("a.txt"));
        Assert.Equal(Time(11), local.GetModified("sub/b.txt"));
    }

    [Theory]
    [InlineData("remote edit", 50)]
    [InlineData("CONTENT", 50)] // Same size: only the time shows the edit.
    public async Task TwoWay_ServerKeepsItsOwnTime_LaterRemoteEditIsStillPulled(string edited, int minute)
    {
        var remote = new InMemoryRemote { ServerTime = Time(40) };
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "content", Time(10));
        var manifest = await RunTwoWayAsync(remote, local, null);
        remote.PutFile("/a.txt", edited, Time(minute));

        manifest = await RunTwoWayAsync(remote, local, manifest);
        await RunTwoWayAsync(remote, local, manifest);

        Assert.Equal(edited, local.ReadText("a.txt"));
        Assert.Equal(1, remote.DownloadAttempts);
        Assert.Single(remote.Writes);
    }

    [Fact]
    public async Task TwoWay_ServerKeepsItsOwnTime_LocalEditOlderThanTheServerTimeIsPushed()
    {
        // Saved while the upload was still running: newer than what was uploaded, but older than
        // the time the server gave the upload. It must not be overwritten by the old content.
        var remote = new InMemoryRemote { ServerTime = Time(40) };
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "content", Time(10));
        var manifest = await RunTwoWayAsync(remote, local, null);
        local.PutFile("a.txt", "saved during upload", Time(30));

        await RunTwoWayAsync(remote, local, manifest);

        Assert.Equal("saved during upload", local.ReadText("a.txt"));
        Assert.Equal("saved during upload", remote.ReadText("/a.txt"));
    }

    [Fact]
    public async Task TwoWay_FailedPush_KeepsTheRememberedTime()
    {
        var remote = new InMemoryRemote { ServerTime = Time(40) };
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "content", Time(10));
        var manifest = await RunTwoWayAsync(remote, local, null);
        local.PutFile("a.txt", "edited", Time(30));
        remote.HardFailUploads.Add("a.txt");
        manifest = await RunTwoWayAsync(remote, local, manifest);
        remote.HardFailUploads.Clear();

        await RunTwoWayAsync(remote, local, manifest);

        Assert.Equal("edited", remote.ReadText("/a.txt"));
        Assert.Equal(0, remote.DownloadAttempts);
    }

    [Fact]
    public async Task TwoWay_PulledFile_ForgetsTheTimeOfItsEarlierUpload()
    {
        // A local copy older than the uploaded one is replaced by the remote content; the remembered
        // time must go with it, or the next run would push the file it just downloaded.
        var remote = new InMemoryRemote { ServerTime = Time(40) };
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "content", Time(10));
        var manifest = await RunTwoWayAsync(remote, local, null);
        local.PutFile("a.txt", "older", Time(5));

        manifest = await RunTwoWayAsync(remote, local, manifest);
        await RunTwoWayAsync(remote, local, manifest);

        Assert.Equal("content", local.ReadText("a.txt"));
        Assert.Equal(1, remote.DownloadAttempts);
        Assert.Single(remote.Writes);
    }

    [Fact]
    public async Task TwoWay_RemoteReplacedRightAfterTheUpload_IsPulled()
    {
        // Another client was faster than the check after the upload: the size gives it away.
        var remote = new InMemoryRemote { ServerTime = Time(40) };
        remote.BeforeFileLookup = () => remote.PutFile("/a.txt", "from another client", Time(41));
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "content", Time(10));
        var manifest = await RunTwoWayAsync(remote, local, null);

        await RunTwoWayAsync(remote, local, manifest);

        Assert.Equal("from another client", local.ReadText("a.txt"));
    }

    [Theory]
    [InlineData(SyncMode.TwoWay, false)]
    [InlineData(SyncMode.TwoWay, true)]
    [InlineData(SyncMode.Push, false)]
    [InlineData(SyncMode.Push, true)]
    public async Task FileSavedWhileWaitingForItsUpload_KeepsTheLocalContent(SyncMode mode, bool savedAgain)
    {
        // b.txt gets another size after its folder was listed, while a.txt is still uploading, and
        // maybe once more during its own upload. The server time is newer than both edits.
        var remote = new InMemoryRemote { ServerTime = Time(40) };
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "one", Time(10));
        local.PutFile("b.txt", "two", Time(10));
        remote.BeforeFileLookup = () =>
        {
            if (remote.FileLookups == 1)
                local.PutFile("b.txt", "saved while waiting", Time(20));
            else if (savedAgain && remote.FileLookups == 2)
                local.PutFile("b.txt", "saved again during the upload", Time(30));
        };
        string expected = savedAgain ? "saved again during the upload" : "saved while waiting";

        SyncManifest? manifest = null;
        for (int run = 0; run < 3; run++)
            manifest = mode == SyncMode.Push
                ? await RunPushAsync(remote, local, manifest, indexed: true)
                : await RunTwoWayAsync(remote, local, manifest);

        Assert.Equal(0, remote.DownloadAttempts);
        Assert.Equal(expected, local.ReadText("b.txt"));
        Assert.Equal(expected, remote.ReadText("/b.txt"));
        Assert.Equal(["upload:a.txt", "upload:b.txt", "upload:b.txt"], remote.Writes);
    }

    [Fact]
    public async Task TwoWay_ServerKeepsTheGivenTime_IsAskedOnlyOnceAndNothingIsRemembered()
    {
        var remote = new InMemoryRemote();
        var local = new InMemoryFileService();
        for (int i = 0; i < 5; i++)
            local.PutFile($"{i}.txt", "content", Time(10));

        var manifest = await RunTwoWayAsync(remote, local, null);

        Assert.Equal(1, remote.FileLookups);
        Assert.Empty(manifest.UploadTimes);
    }

    [Fact]
    public async Task TwoWay_FailedTimeCheck_DoesNotFailTheUpload()
    {
        var remote = new InMemoryRemote
        {
            ServerTime = Time(40),
            BeforeFileLookup = () => throw new IOException("lookup failed")
        };
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "content", Time(10));

        var failures = await SyncCollectingFailuresAsync(remote, local, SyncMode.TwoWay);

        Assert.Empty(failures);
        Assert.True(remote.HasFile("/a.txt"));
    }

    /// <summary>
    /// One push run, indexed or listing the remote completely; the manifest passes through its JSON.
    /// </summary>
    private static async Task<SyncManifest> RunPushAsync(
        InMemoryRemote remote, InMemoryFileService local, SyncManifest? previous, bool indexed)
        => SyncManifest.Deserialize((await ((ICloudConnection)remote).SyncAsync(
            local, User, RemoteRoot, LocalRoot, SyncMode.Push,
            new CloudSyncTransferOptions(new CloudSyncAdvancedSettings()) { UploadTimes = previous },
            previousManifest: indexed ? previous : null))!.Serialize())!;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Push_ServerKeepsItsOwnTime_LocalEditOlderThanTheServerTimeIsPushed(bool indexed)
    {
        // Saved while the upload was still running; without the remembered time it would never arrive.
        var remote = new InMemoryRemote { ServerTime = Time(40) };
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "content", Time(10));
        var manifest = await RunPushAsync(remote, local, null, indexed);
        // An unchanged run in between must keep what it knows, also when it skips the listing.
        manifest = await RunPushAsync(remote, local, manifest, indexed);
        local.PutFile("a.txt", "saved during upload", Time(30));

        await RunPushAsync(remote, local, manifest, indexed);

        Assert.Equal("saved during upload", remote.ReadText("/a.txt"));
        Assert.Equal(2, remote.Writes.Count);
    }

    [Fact]
    public async Task Push_ServerClockBehind_FullRunsDoNotUploadAgain()
    {
        var remote = new InMemoryRemote { ServerTime = Time(5) };
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "content", Time(10));

        SyncManifest? manifest = null;
        for (int run = 0; run < 3; run++)
            manifest = await RunPushAsync(remote, local, manifest, indexed: false);

        Assert.Single(remote.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Push_ServerKeepsItsOwnTime_NewerRemoteEditIsStillKept(bool indexed)
    {
        var remote = new InMemoryRemote { ServerTime = Time(40) };
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "content", Time(10));
        var manifest = await RunPushAsync(remote, local, null, indexed);
        remote.PutFile("/a.txt", "remote edit", Time(50));
        local.PutFile("a.txt", "older local edit", Time(30));

        await RunPushAsync(remote, local, manifest, indexed);

        Assert.Equal("remote edit", remote.ReadText("/a.txt"));
    }

    [Fact]
    public async Task SwitchFromPushToTwoWay_DownloadsNothingThatWasOnlyUploaded()
    {
        var remote = new InMemoryRemote { ServerTime = Time(40) };
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "content", Time(10));
        var manifest = await RunPushAsync(remote, local, null, indexed: true);

        await RunTwoWayAsync(remote, local, manifest);

        Assert.Equal(0, remote.DownloadAttempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchToPull_DownloadsNothingThatWasOnlyUploaded(bool fromPush)
    {
        var remote = new InMemoryRemote { ServerTime = Time(40) };
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "content", Time(10));
        SyncManifest manifest = fromPush
            ? await RunPushAsync(remote, local, null, indexed: true)
            : await RunTwoWayAsync(remote, local, null);

        // The second run proves that a pull keeps what it knows.
        manifest = await RunPullAsync(remote, local, manifest);
        manifest = await RunPullAsync(remote, local, manifest);

        Assert.Equal(0, remote.DownloadAttempts);
        Assert.Equal(Time(10), local.GetModified("a.txt"));

        remote.PutFile("/a.txt", "remote edit", Time(50));
        await RunPullAsync(remote, local, manifest);

        Assert.Equal("remote edit", local.ReadText("a.txt"));
    }

    private static async Task<SyncManifest> RunPullAsync(
        InMemoryRemote remote, InMemoryFileService local, SyncManifest? previous)
        => SyncManifest.Deserialize((await ((ICloudConnection)remote).SyncAsync(
            local, User, RemoteRoot, LocalRoot, SyncMode.Pull,
            new CloudSyncTransferOptions(new CloudSyncAdvancedSettings()),
            previousManifest: previous))!.Serialize())!;

    [Fact]
    public async Task TwoWay_FileSavedRightBeforeTheUpload_DoesNotStopTheTimeChecks()
    {
        // Its own time matches the server's upload time by chance; the server still ignores times.
        DateTime now = DateTime.UtcNow;
        var remote = new InMemoryRemote { ServerTime = now };
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "just saved", now.AddSeconds(-1));
        local.PutFile("b.txt", "old", Time(10));
        var manifest = await RunTwoWayAsync(remote, local, null);

        await RunTwoWayAsync(remote, local, manifest);

        Assert.Equal(0, remote.DownloadAttempts);
        Assert.Equal(Time(10), local.GetModified("b.txt"));
    }

    /// <summary>A two-way run that is cancelled after its first upload; returns the manifest JSON to store.</summary>
    private static async Task<string?> RunInterruptedAsync(
        InMemoryRemote remote, InMemoryFileService local, string? stored)
    {
        using var cancellation = new CancellationTokenSource();
        remote.BeforeFileLookup = cancellation.Cancel;
        SyncManifest? reached = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ((ICloudConnection)remote).SyncAsync(
            local, User, RemoteRoot, LocalRoot, SyncMode.TwoWay,
            new CloudSyncTransferOptions(new CloudSyncAdvancedSettings()) { Interrupted = manifest => reached = manifest },
            previousManifest: SyncManifest.Deserialize(stored),
            cancellationToken: cancellation.Token));
        remote.BeforeFileLookup = null;
        return SyncManifest.KeepUploadTimes(stored, reached!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoWay_InterruptedRun_KeepsTheTimesOfItsUploads(bool hasBaseline)
    {
        var remote = new InMemoryRemote { ServerTime = Time(40) };
        var local = new InMemoryFileService();
        string? stored = hasBaseline ? (await RunTwoWayAsync(remote, local, null)).Serialize() : null;
        local.PutFile("a.txt", "one", Time(10));
        local.PutFile("b.txt", "two", Time(11));

        stored = await RunInterruptedAsync(remote, local, stored);
        Assert.Single(remote.Writes);
        await RunTwoWayAsync(remote, local, SyncManifest.Deserialize(stored));

        Assert.Equal(0, remote.DownloadAttempts);
        Assert.Equal(["upload:a.txt", "upload:b.txt"], remote.Writes.Order());
        Assert.Equal(Time(10), local.GetModified("a.txt"));
    }

    [Fact]
    public async Task TwoWay_InterruptedFirstRun_IsNoBaselineForDeletions()
    {
        // The run was stopped to correct the remote folder: what it uploaded to the wrong one is
        // missing in the right one, but was not deleted there.
        var local = new InMemoryFileService();
        local.PutFile("a.txt", "one", Time(10));
        local.PutFile("b.txt", "two", Time(11));
        string? stored = await RunInterruptedAsync(new InMemoryRemote { ServerTime = Time(40) }, local, null);
        var corrected = new InMemoryRemote { ServerTime = Time(41) };

        await RunTwoWayAsync(corrected, local, SyncManifest.Deserialize(stored), syncDeletions: true);

        Assert.True(corrected.HasFile("/a.txt"));
        Assert.Equal("one", local.ReadText("a.txt"));
    }
}
