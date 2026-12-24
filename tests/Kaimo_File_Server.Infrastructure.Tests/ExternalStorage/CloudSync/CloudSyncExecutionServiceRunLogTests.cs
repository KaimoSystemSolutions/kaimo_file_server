using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security.Credentials;
using Kaimo_File_Server.Core.Services.Auditing;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Core.Services.ExternalStorage;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Infrastructure.ExternalStorage.Cloud;
using Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;
using Kaimo_File_Server.Infrastructure.Repositories.ExternalStorage;
using Kaimo_File_Server.Web.Services.Credentials;
using Microsoft.AspNetCore.DataProtection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.ExternalStorage.CloudSync;

/// <summary>
/// Every run leaves a history row: running at start, then the final status on every exit
/// path. The history never changes or delays the sync result.
/// </summary>
public sealed class CloudSyncExecutionServiceRunLogTests : DatabaseTestBase
{
    private readonly ShareDefinition _share = new("docs", "/data/docs");
    private readonly SyncDefinition _definition;
    private readonly StorageConnection _connection;
    private readonly UserContext _actor = new(new User(Guid.NewGuid(), "Admin", "admin", "hash", "nt"), [], [], []);
    private readonly CancellationTokenSource _leaseLost = new();
    private readonly SignalingRuns _runs;
    private bool _completionWriteFails;
    private string? _storedManifest;

    public CloudSyncExecutionServiceRunLogTests()
    {
        _definition = new SyncDefinition
        {
            ConnectionId = Guid.NewGuid(),
            LocalShareId = _share.Id,
            LocalPath = "projects",
            RemotePath = "/remote",
            Mode = SyncMode.TwoWay,
            DisplayName = "Projects"
        };
        _connection = new StorageConnection
        {
            Id = _definition.ConnectionId,
            ProviderId = "google",
            Name = "Google Vertrieb",
            State = StorageConnectionState.Ready
        };
        _runs = new SignalingRuns(new SyncRunRepository(DbFactory));
    }

    private delegate Task<SyncManifest?> SyncBody(
        CloudSyncTransferOptions? options, ICollection<SyncFailure>? failures, CancellationToken token);

    private async Task<CloudSyncExecutionResult> RunAsync(
        SyncBody body, ISyncRunRepository? runs = null, CancellationToken cancellationToken = default)
    {
        var vault = new DataProtectionCredentialVault(new EphemeralDataProtectionProvider());
        _connection.EncryptedCredentialPayload = vault.ProtectConnectionCredentials(
            _connection, new Dictionary<string, string>());
        var shares = new Mock<IShareRepository>();
        shares.Setup(r => r.GetByIdAsync(_share.Id)).ReturnsAsync(_share);
        shares.Setup(r => r.UpdateCloudSyncRuntimeStateAsync(_share.Id, "projects", It.IsAny<DateTime?>(),
                It.IsAny<IReadOnlyDictionary<string, string>>()))
            .ReturnsAsync(true);
        var cloud = new Mock<ICloudConnection>();
        cloud.Setup(c => c.SyncAsync(
                It.IsAny<IFileService>(), It.IsAny<UserContext>(), "/remote", "projects", _definition.Mode,
                It.IsAny<CloudSyncTransferOptions?>(), It.IsAny<SyncManifest?>(), It.IsAny<Action<string?, int>?>(),
                It.IsAny<ICollection<SyncFailure>?>(), It.IsAny<CancellationToken>()))
            .Returns((IFileService _, UserContext _, string _, string _, SyncMode _, CloudSyncTransferOptions? options,
                    SyncManifest? _, Action<string?, int>? _, ICollection<SyncFailure>? failures, CancellationToken token)
                => body(options, failures, token));
        var providers = new Mock<ICloudProviderFactory>();
        providers.Setup(f => f.CreateOrLoad(_share.Id, It.IsAny<SyncedFolder>())).Returns(cloud.Object);
        var files = new Mock<IFileServiceFactory>();
        files.Setup(f => f.CreateForSyncRun(It.IsAny<ShareDefinition>())).Returns(Mock.Of<IFileService>());
        var definitions = new Mock<ISyncDefinitionRepository>();
        definitions.Setup(r => r.GetBySharePathAsync(_share.Id, "projects", It.IsAny<CancellationToken>()))
            .ReturnsAsync(_definition);
        definitions.Setup(r => r.GetManifestAsync(_definition.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_storedManifest);
        if (_completionWriteFails)
            definitions.Setup(r => r.MarkCompletedAsync(_definition.Id, It.IsAny<DateTime>(),
                    It.IsAny<IReadOnlyList<SyncFailure>?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TimeoutException("database timeout"));
        var connections = new Mock<IStorageConnectionRepository>();
        connections.Setup(r => r.GetAsync(_connection.Id, It.IsAny<CancellationToken>())).ReturnsAsync(_connection);
        var lease = new Mock<ICloudSyncOperationLease>();
        lease.SetupGet(l => l.LeaseLost).Returns(_leaseLost.Token);
        var operations = new Mock<ICloudSyncOperationCoordinator>();
        operations.Setup(o => o.TryBeginSyncAsync(_share.Id, "projects", It.IsAny<CancellationToken>()))
            .ReturnsAsync(lease.Object);

        var sut = new CloudSyncExecutionService(
            shares.Object, definitions.Object, connections.Object, vault,
            Mock.Of<ILegacyCloudSyncMigrationService>(), providers.Object, files.Object, operations.Object,
            syncRuns: runs ?? _runs);
        return await sut.RunAsync(_share.Id, "projects", _actor, cancellationToken: cancellationToken);
    }

    /// <summary>The writer finishes after the sync returned; wait for it, then read its final row.</summary>
    private async Task<SyncRun> FinishedRunAsync()
    {
        await _runs.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return Assert.Single(await new SyncRunRepository(DbFactory).ListRunsAsync(_definition.Id, 5));
    }

    /// <summary>Real repository that reports the start row and signals the final write.</summary>
    private sealed class SignalingRuns(SyncRunRepository inner) : ISyncRunRepository
    {
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SyncRunStatus? StartedAs { get; private set; }

        public Task InsertRunAsync(SyncRun run, CancellationToken cancellationToken = default)
        {
            StartedAs = run.Status;
            return inner.InsertRunAsync(run, cancellationToken);
        }

        public async Task CompleteRunAsync(SyncRun run, CancellationToken cancellationToken = default)
        {
            await inner.CompleteRunAsync(run, cancellationToken);
            Completed.TrySetResult();
        }

        public Task InsertItemsAsync(IReadOnlyList<SyncRunItem> items, CancellationToken cancellationToken = default)
            => inner.InsertItemsAsync(items, cancellationToken);
        public Task ReplaceItemsAsync(IReadOnlyCollection<long> removeIds, IReadOnlyList<SyncRunItem> add,
            CancellationToken cancellationToken = default) => inner.ReplaceItemsAsync(removeIds, add, cancellationToken);
        public Task<IReadOnlyList<SyncRun>> ListRunsAsync(Guid syncDefinitionId, int take, bool onlyWithChanges = false, CancellationToken cancellationToken = default)
            => inner.ListRunsAsync(syncDefinitionId, take, onlyWithChanges, cancellationToken);
        public Task<SyncRun?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default)
            => inner.GetRunAsync(runId, cancellationToken);
        public Task<IReadOnlyList<SyncRunItem>> GetItemsAsync(Guid runId, CancellationToken cancellationToken = default)
            => inner.GetItemsAsync(runId, cancellationToken);
        public Task<IReadOnlyList<SyncPathHistoryEntry>> GetPathHistoryAsync(Guid syncDefinitionId, string path, int take,
            CancellationToken cancellationToken = default) => inner.GetPathHistoryAsync(syncDefinitionId, path, take, cancellationToken);
        public Task<IReadOnlyList<SyncRun>> ListDeletedSyncsAsync(CancellationToken cancellationToken = default)
            => inner.ListDeletedSyncsAsync(cancellationToken);
        public Task<int> DeleteItemsBeforeAsync(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default)
            => inner.DeleteItemsBeforeAsync(cutoffUtc, batchSize, cancellationToken);
        public Task<int> DeleteRunsBeforeAsync(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default)
            => inner.DeleteRunsBeforeAsync(cutoffUtc, batchSize, cancellationToken);
        public Task<int> MarkStaleRunsInterruptedAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default)
            => inner.MarkStaleRunsInterruptedAsync(startedBeforeUtc, cancellationToken);
    }

    [Fact]
    public async Task Success_WritesSnapshotActorAndRecordedChanges()
    {
        var result = await RunAsync((options, _, _) =>
        {
            options!.Recorder!.Created("projects/a.txt", false, SyncRunDirection.ToLocal, 7, DateTime.UtcNow);
            return Task.FromResult<SyncManifest?>(null);
        });

        Assert.Equal(CloudSyncExecutionResult.Completed, result);
        var run = await FinishedRunAsync();
        Assert.Equal(SyncRunStatus.Succeeded, run.Status);
        Assert.Equal(SyncRunStatus.Running, _runs.StartedAs);
        Assert.Equal(("Projects", "projects", "/remote", "Google Vertrieb", "google"),
            (run.DisplayName, run.LocalPath, run.RemotePath, run.ConnectionName, run.ProviderId));
        Assert.Equal((SyncMode.TwoWay, _share.Id, _actor.User.Id), (run.Mode, run.LocalShareId, run.ActorUserId!.Value));
        Assert.Equal((1, 7L), (run.CreatedToLocal, run.BytesDownloaded));
        Assert.Single(await new SyncRunRepository(DbFactory).GetItemsAsync(run.Id));
    }

    // The transfer is what the audit log attributes to the user and the run; the bookkeeping around it is not.
    [Fact]
    public async Task Transfer_RunsUnderTheUserAndTheRunId()
    {
        AuditActor? during = null;

        await RunAsync((_, _, _) =>
        {
            during = AuditActor.Current;
            return Task.FromResult<SyncManifest?>(null);
        });

        var run = await FinishedRunAsync();
        Assert.Equal(new AuditActor(_actor.User.Id, "admin", null, run.Id), during);
        Assert.Null(AuditActor.Current);
    }

    /// <summary>
    /// A mirroring push deletes a moved folder as one item; only the previous run's paths tell
    /// what it held. They must reach the history also when the run itself does not trust the index.
    /// </summary>
    [Theory]
    [InlineData(PushComparisonMode.Index)]
    [InlineData(PushComparisonMode.Full)]
    public async Task Push_MovedFolder_IsRecordedAsOneMove(PushComparisonMode comparison)
    {
        _definition.Mode = SyncMode.Push;
        _definition.AdvancedSettings = new CloudSyncAdvancedSettings { PushMirror = true, PushComparison = comparison };
        var lastRun = new SyncManifest(["projects/old", "projects/old/a.txt"])
        {
            Target = CloudSyncExecutionService.PushTarget(_connection.Id, "/remote", _share.Id, "projects"),
            FullScanAtUtc = DateTime.UtcNow
        };
        _storedManifest = lastRun.Serialize();

        await RunAsync((options, _, _) =>
        {
            options!.Recorder!.Created("projects/new", true, SyncRunDirection.ToRemote, null, DateTime.UtcNow);
            options.Recorder.Created("projects/new/a.txt", false, SyncRunDirection.ToRemote, 7, DateTime.UtcNow);
            options.Recorder.Deleted("projects/old", true, SyncRunDirection.ToRemote, null, null);
            return Task.FromResult<SyncManifest?>(null);
        });

        var run = await FinishedRunAsync();
        var rows = await new SyncRunRepository(DbFactory).GetItemsAsync(run.Id);
        Assert.All(rows, row => Assert.Equal(SyncRunAction.Moved, row.Action));
        Assert.Equal("projects/old", Assert.Single(rows, row => row.IsDirectory).OldPath);
    }

    [Fact]
    public async Task ItemFailures_ArePartiallyFailed()
    {
        var result = await RunAsync((_, failures, _) =>
        {
            failures!.Add(new SyncFailure("projects/x", SyncFailureOperation.Download, "disk full"));
            return Task.FromResult<SyncManifest?>(null);
        });

        Assert.Equal(CloudSyncExecutionResult.CompletedWithErrors, result);
        var run = await FinishedRunAsync();
        Assert.Equal((SyncRunStatus.PartiallyFailed, 1), (run.Status, run.FailureCount));
    }

    [Fact]
    public async Task Exception_IsFailedWithTheClassifiedErrorCode()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => RunAsync((_, _, _) => throw new HttpRequestException("down")));

        var run = await FinishedRunAsync();
        Assert.Equal((SyncRunStatus.Failed, "connection_failed"), (run.Status, run.ErrorCode));
    }

    [Fact]
    public async Task FailedCompletionWrite_IsNotRecordedAsSucceeded()
    {
        _completionWriteFails = true;

        await Assert.ThrowsAsync<TimeoutException>(() => RunAsync((_, _, _) => Task.FromResult<SyncManifest?>(null)));

        Assert.Equal(SyncRunStatus.Failed, (await FinishedRunAsync()).Status);
    }

    [Fact]
    public async Task LeaseLost_IsInterrupted()
    {
        var result = await RunAsync(async (_, _, token) =>
        {
            _leaseLost.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return null;
        });

        Assert.Equal(CloudSyncExecutionResult.Interrupted, result);
        Assert.Equal(SyncRunStatus.Interrupted, (await FinishedRunAsync()).Status);
    }

    [Fact]
    public async Task UserCancellation_IsCancelled()
    {
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(async (_, _, token) =>
        {
            cancel.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return null;
        }, cancellationToken: cancel.Token));

        Assert.Equal(SyncRunStatus.Cancelled, (await FinishedRunAsync()).Status);
    }

    [Fact]
    public async Task NativeRsyncRun_IsRecordedWithoutItemDetails()
    {
        _definition.Mode = SyncMode.Pull;
        var optimized = new Mock<IOptimizedStorageSync>();
        optimized.Setup(o => o.SynchronizeAsync(It.IsAny<OptimizedSyncRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)[]);
        var session = new Mock<IStorageSession>();
        session.SetupGet(s => s.OptimizedSync).Returns(optimized.Object);
        var provider = new Mock<IStorageConnectionProvider>();
        provider.SetupGet(p => p.Capabilities).Returns(StorageProviderCapabilities.Sync | StorageProviderCapabilities.OptimizedSync);
        provider.Setup(p => p.OpenSessionAsync(_connection, It.IsAny<CancellationToken>())).ReturnsAsync(session.Object);
        var catalog = new Mock<IStorageConnectionProviderCatalog>();
        catalog.Setup(c => c.GetRequired("google")).Returns(provider.Object);
        var shares = new Mock<IShareRepository>();
        shares.Setup(r => r.GetByIdAsync(_share.Id)).ReturnsAsync(_share);
        var definitions = new Mock<ISyncDefinitionRepository>();
        definitions.Setup(r => r.GetBySharePathAsync(_share.Id, "projects", It.IsAny<CancellationToken>()))
            .ReturnsAsync(_definition);
        var connections = new Mock<IStorageConnectionRepository>();
        connections.Setup(r => r.GetAsync(_connection.Id, It.IsAny<CancellationToken>())).ReturnsAsync(_connection);
        var sut = new CloudSyncExecutionService(
            shares.Object, definitions.Object, connections.Object, Mock.Of<ICredentialVault>(),
            Mock.Of<ILegacyCloudSyncMigrationService>(), Mock.Of<ICloudProviderFactory>(), Mock.Of<IFileServiceFactory>(),
            new InMemoryCloudSyncOperationCoordinator(TimeProvider.System), catalog.Object,
            syncRuns: _runs);

        Assert.Equal(CloudSyncExecutionResult.Completed, await sut.RunAsync(_share.Id, "projects", _actor));

        var run = await FinishedRunAsync();
        Assert.Equal(SyncRunStatus.Succeeded, run.Status);
        Assert.False(run.HasItemDetails);
    }

    [Fact]
    public async Task BrokenHistoryStore_DoesNotAffectTheSync()
    {
        var broken = new Mock<ISyncRunRepository>(MockBehavior.Strict);
        broken.Setup(r => r.InsertRunAsync(It.IsAny<SyncRun>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database down"));
        broken.Setup(r => r.CompleteRunAsync(It.IsAny<SyncRun>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database down"));

        var result = await RunAsync((options, _, _) =>
        {
            options!.Recorder!.Created("projects/a.txt", false, SyncRunDirection.ToLocal, 7, DateTime.UtcNow);
            return Task.FromResult<SyncManifest?>(null);
        }, broken.Object);

        Assert.Equal(CloudSyncExecutionResult.Completed, result);
    }
}
