using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security.Credentials;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Core.Services.ExternalStorage;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Infrastructure.ExternalStorage.Cloud;
using Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;
using Kaimo_File_Server.Web.Services.Credentials;
using Microsoft.AspNetCore.DataProtection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.ExternalStorage.CloudSync;

/// <summary>
/// A push run hands the previous run's index to the engine only while it still describes the
/// same local/remote pair and the periodic full scan is not due.
/// </summary>
public sealed class CloudSyncExecutionServicePushIndexTests
{
    private readonly ShareDefinition _share = new("docs", "/data/docs");
    private readonly SyncDefinition _definition;
    private readonly Mock<ICloudConnection> _connection = new();
    private readonly CloudSyncExecutionService _sut;
    private readonly List<SyncManifest?> _received = [];
    private readonly List<CloudSyncTransferOptions?> _receivedOptions = [];
    private string? _savedManifest;

    // Runs while the provider syncs, e.g. to request a full check in the middle of a run.
    private Action? DuringRun { get; set; }

    // Runs when a run writes its manifest, before the update is applied: a writer that got in first.
    private Action? BeforeManifestWrite { get; set; }

    public CloudSyncExecutionServicePushIndexTests()
    {
        _definition = new SyncDefinition
        {
            ConnectionId = Guid.NewGuid(),
            LocalShareId = _share.Id,
            LocalPath = "projects",
            RemotePath = "/remote",
            Mode = SyncMode.Push
        };
        var storageConnection = new StorageConnection
        {
            Id = _definition.ConnectionId,
            ProviderId = "google",
            Name = "Push test",
            State = StorageConnectionState.Ready
        };
        var vault = new DataProtectionCredentialVault(new EphemeralDataProtectionProvider());
        storageConnection.EncryptedCredentialPayload = vault.ProtectConnectionCredentials(
            storageConnection, new Dictionary<string, string>());

        var shares = new Mock<IShareRepository>();
        shares.Setup(repository => repository.GetByIdAsync(_share.Id)).ReturnsAsync(_share);
        var definitions = new Mock<ISyncDefinitionRepository>();
        definitions.Setup(repository => repository.GetBySharePathAsync(
                _share.Id, "projects", It.IsAny<CancellationToken>()))
            .ReturnsAsync(_definition);
        definitions.Setup(repository => repository.GetManifestAsync(_definition.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _savedManifest);
        definitions.Setup(repository => repository.SaveManifestAsync(
                _definition.Id, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string?, CancellationToken>((_, json, _) => _savedManifest = json)
            .Returns(Task.CompletedTask);
        definitions.Setup(repository => repository.UpdateManifestAsync(
                _definition.Id, It.IsAny<Func<string?, string?>>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, Func<string?, string?> update, CancellationToken _) =>
            {
                BeforeManifestWrite?.Invoke();
                _savedManifest = update(_savedManifest);
                return Task.CompletedTask;
            });
        var storageConnections = new Mock<IStorageConnectionRepository>();
        storageConnections.Setup(repository => repository.GetAsync(
                storageConnection.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storageConnection);

        _connection.Setup(cloud => cloud.SyncAsync(
                It.IsAny<IFileService>(), It.IsAny<UserContext>(), It.IsAny<string>(), "projects",
                It.IsAny<SyncMode>(), It.IsAny<CloudSyncTransferOptions?>(), It.IsAny<SyncManifest?>(),
                It.IsAny<Action<string?, int>?>(), It.IsAny<ICollection<SyncFailure>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((IFileService _, UserContext _, string _, string _, SyncMode _,
                CloudSyncTransferOptions? options, SyncManifest? previous, Action<string?, int>? _,
                ICollection<SyncFailure>? _, CancellationToken _) =>
            {
                _received.Add(previous);
                _receivedOptions.Add(options);
                DuringRun?.Invoke();
                var index = new SyncManifest();
                index.RecordFile("/a.txt", 3, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
                return Task.FromResult<SyncManifest?>(index);
            });
        var providers = new Mock<ICloudProviderFactory>();
        providers.Setup(factory => factory.CreateOrLoad(_share.Id, It.IsAny<SyncedFolder>()))
            .Returns(_connection.Object);
        var files = new Mock<IFileServiceFactory>();
        files.Setup(factory => factory.CreateForSyncRun(It.IsAny<ShareDefinition>()))
            .Returns(Mock.Of<IFileService>());

        _sut = new CloudSyncExecutionService(
            shares.Object,
            definitions.Object,
            storageConnections.Object,
            vault,
            Mock.Of<ILegacyCloudSyncMigrationService>(),
            providers.Object,
            files.Object,
            new InMemoryCloudSyncOperationCoordinator(TimeProvider.System));
    }

    private Task<CloudSyncExecutionResult> RunAsync(CancellationToken cancellationToken = default)
        => _sut.RunAsync(_share.Id, "projects",
            new UserContext(new User(Guid.NewGuid(), "Scheduler", "scheduler", "hash", "nt"), [], [], []),
            cancellationToken: cancellationToken);

    [Fact]
    public async Task Push_SecondRun_GetsTheIndexOfTheFirst()
    {
        await RunAsync();
        await RunAsync();

        Assert.Null(_received[0]);
        Assert.NotNull(_received[1]);
        Assert.True(_received[1]!.IsUnchangedFile("/a.txt", 3, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoWay_GetsTheManifestOfTheLastRun_WithAndWithoutDeletions(bool syncDeletions)
    {
        // Without deletions it still carries the server times of uploaded files.
        _definition.Mode = SyncMode.TwoWay;
        _definition.AdvancedSettings = new CloudSyncAdvancedSettings { SyncDeletions = syncDeletions };

        await RunAsync();
        await RunAsync();

        Assert.True(_received[1]!.Contains("/a.txt"));
    }

    [Fact]
    public async Task Pull_GetsTheServerTimesOfFilesUploadedBeforeTheModeChanged()
    {
        await RunAsync();
        _definition.Mode = SyncMode.Pull;

        await RunAsync();

        Assert.True(_receivedOptions[1]!.UploadTimes!.Contains("/a.txt"));
    }

    [Theory]
    [InlineData(SyncMode.TwoWay, true)]
    [InlineData(SyncMode.TwoWay, false)]
    [InlineData(SyncMode.Push, true)]
    [InlineData(SyncMode.Push, false)]
    public async Task InterruptedRun_StoresTheServerTimesOfItsUploads(SyncMode mode, bool cancelled)
    {
        _definition.Mode = mode;
        await RunAsync();
        string before = _savedManifest!;
        var reached = new SyncManifest();
        reached.RecordUploadTime("/b.txt", 7, DateTime.UnixEpoch, DateTime.UnixEpoch.AddHours(1));
        using var cancellation = new CancellationTokenSource();
        DuringRun = () =>
        {
            _receivedOptions[^1]!.Interrupted!(reached);
            if (cancelled)
                cancellation.Cancel();
            cancellation.Token.ThrowIfCancellationRequested();
            throw new IOException("connection lost");
        };

        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(cancellation.Token));

        Assert.Equal(SyncManifest.KeepUploadTimes(before, reached), _savedManifest);
        Assert.NotEqual(before, _savedManifest);
    }

    [Fact]
    public async Task Push_AfterTheRemoteFolderChanged_RunsWithoutIndex()
    {
        await RunAsync();
        _definition.RemotePath = "/elsewhere";

        await RunAsync();

        Assert.Null(_received[1]);
    }

    [Fact]
    public async Task Push_IndexDueForFullScan_RunsWithoutIndexAndRestartsTheInterval()
    {
        await RunAsync();
        var stale = SyncManifest.Deserialize(_savedManifest)!;
        stale.FullScanAtUtc = DateTime.UtcNow - SyncManifest.PushFullScanInterval - TimeSpan.FromMinutes(1);
        _savedManifest = stale.Serialize();

        await RunAsync();
        await RunAsync();

        Assert.Null(_received[1]);
        Assert.NotNull(_received[2]);
    }

    [Fact]
    public async Task Push_WithFullComparison_NeverGetsAnIndexButKeepsItFreshForASwitchBack()
    {
        _definition.AdvancedSettings = new CloudSyncAdvancedSettings { PushComparison = PushComparisonMode.Full };

        await RunAsync();
        await RunAsync();
        // Switching back to the index trusts the state the last full run left behind.
        _definition.AdvancedSettings = new CloudSyncAdvancedSettings { PushComparison = PushComparisonMode.Index };
        await RunAsync();

        Assert.Null(_received[0]);
        Assert.Null(_received[1]);
        Assert.NotNull(_received[2]);
    }

    [Fact]
    public async Task Push_WithoutAUsableIndex_StillGetsTheServerTimesOfUploadedFiles()
    {
        _definition.AdvancedSettings = new CloudSyncAdvancedSettings { PushComparison = PushComparisonMode.Full };

        await RunAsync();
        await RunAsync();

        Assert.Null(_received[1]);
        Assert.True(_receivedOptions[1]!.UploadTimes!.Contains("/a.txt"));
    }

    [Fact]
    public async Task Push_ShorterCheckInterval_RunsWithoutIndexOnceItIsDue()
    {
        _definition.AdvancedSettings = new CloudSyncAdvancedSettings { PushVerifyIntervalHours = 2 };
        await RunAsync();
        AgeLastFullScan(TimeSpan.FromHours(3));

        await RunAsync();

        Assert.Null(_received[1]);
    }

    [Fact]
    public async Task Push_LongerCheckInterval_KeepsTrustingAnIndexOlderThanTheDefault()
    {
        _definition.AdvancedSettings = new CloudSyncAdvancedSettings { PushVerifyIntervalHours = 72 };
        await RunAsync();
        AgeLastFullScan(TimeSpan.FromHours(30));

        await RunAsync();

        Assert.NotNull(_received[1]);
    }

    private void AgeLastFullScan(TimeSpan age)
    {
        var manifest = SyncManifest.Deserialize(_savedManifest)!;
        manifest.FullScanAtUtc = DateTime.UtcNow - age;
        _savedManifest = manifest.Serialize();
    }

    [Fact]
    public async Task Push_PassesTheKnownFileCountOfTheSameTarget_EvenWithoutAUsableIndex()
    {
        // The mass-deletion guard of the mirror measures against everything the last run
        // left on the remote, also when a full comparison does not trust the index.
        _definition.AdvancedSettings = new CloudSyncAdvancedSettings
        {
            PushMirror = true,
            PushComparison = PushComparisonMode.Full
        };

        await RunAsync();
        await RunAsync();

        Assert.Equal(0, _receivedOptions[0]!.PushMirrorKnownFiles);
        Assert.Equal(1, _receivedOptions[1]!.PushMirrorKnownFiles);
    }

    [Fact]
    public async Task Push_KnownFileCountOfAnotherTarget_IsNotUsed()
    {
        await RunAsync();
        _definition.RemotePath = "/elsewhere";

        await RunAsync();

        Assert.Equal(0, _receivedOptions[1]!.PushMirrorKnownFiles);
    }

    [Fact]
    public async Task Push_AfterAFullCheckWasRequested_RunsWithoutIndexAndRestartsTheInterval()
    {
        await RunAsync();
        _savedManifest = SyncManifest.RequestFullScan(_savedManifest);

        await RunAsync();
        await RunAsync();

        Assert.Null(_received[1]);
        Assert.NotNull(_received[2]);
    }

    [Fact]
    public async Task Push_AFullCheckRequestedDuringAnIndexedRun_IsKeptForTheNextRun()
    {
        await RunAsync();
        DuringRun = () => _savedManifest = SyncManifest.RequestFullScan(_savedManifest);
        await RunAsync();
        DuringRun = null;

        await RunAsync();

        Assert.NotNull(_received[1]);
        Assert.Null(_received[2]);
    }

    [Fact]
    public async Task Push_AFullCheckRequestedWhileTheRunSavesItsIndex_IsKeptForTheNextRun()
    {
        // The request lands after the run last looked at the stored manifest but before its write.
        await RunAsync();
        BeforeManifestWrite = () => _savedManifest = SyncManifest.RequestFullScan(_savedManifest);
        await RunAsync();
        BeforeManifestWrite = null;

        await RunAsync();

        Assert.NotNull(_received[1]);
        Assert.Null(_received[2]);
    }

    [Fact]
    public async Task Push_AFullRun_RestartsTheIntervalWhenNoCheckWasRequestedMeanwhile()
    {
        await RunAsync();

        Assert.NotNull(SyncManifest.ReadFullScanAtUtc(_savedManifest));
    }

    [Fact]
    public async Task Push_AFullCheckRequestedDuringAFullRun_IsKeptForTheNextRun()
    {
        // The full run started before the request, so it cannot count as the requested check.
        await RunAsync();
        AgeLastFullScan(SyncManifest.PushFullScanInterval + TimeSpan.FromHours(1));
        DuringRun = () => _savedManifest = SyncManifest.RequestFullScan(_savedManifest);
        await RunAsync();
        DuringRun = null;

        await RunAsync();

        Assert.Null(_received[1]);
        Assert.Null(_received[2]);
    }

    [Fact]
    public async Task Push_TheRunServingAFullCheckRequest_ClearsItAndRecordsItsScan()
    {
        await RunAsync();
        _savedManifest = SyncManifest.RequestFullScan(_savedManifest);
        DateTime beforeRun = DateTime.UtcNow;

        await RunAsync();

        var header = SyncManifest.ReadPushHeader(_savedManifest);
        Assert.Null(header.FullScanRequestedAtUtc);
        Assert.True(header.FullScanAtUtc >= beforeRun);
    }

    [Fact]
    public async Task Push_StoresTheTargetTheDetailViewExpects()
    {
        await RunAsync();

        Assert.Equal(
            CloudSyncExecutionService.PushTarget(_definition.ConnectionId, _definition.RemotePath, _share.Id, "projects"),
            SyncManifest.ReadPushHeader(_savedManifest).Target);
    }
}
