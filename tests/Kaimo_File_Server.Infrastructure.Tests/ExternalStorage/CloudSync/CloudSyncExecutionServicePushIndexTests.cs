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
    private string? _savedManifest;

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
        var storageConnections = new Mock<IStorageConnectionRepository>();
        storageConnections.Setup(repository => repository.GetAsync(
                storageConnection.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storageConnection);

        _connection.Setup(cloud => cloud.SyncAsync(
                It.IsAny<IFileService>(), It.IsAny<UserContext>(), It.IsAny<string>(), "projects",
                SyncMode.Push, It.IsAny<CloudSyncTransferOptions?>(), It.IsAny<SyncManifest?>(),
                It.IsAny<Action<string?, int>?>(), It.IsAny<ICollection<SyncFailure>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((IFileService _, UserContext _, string _, string _, SyncMode _,
                CloudSyncTransferOptions? _, SyncManifest? previous, Action<string?, int>? _,
                ICollection<SyncFailure>? _, CancellationToken _) =>
            {
                _received.Add(previous);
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

    private Task<CloudSyncExecutionResult> RunAsync()
        => _sut.RunAsync(_share.Id, "projects",
            new UserContext(new User(Guid.NewGuid(), "Scheduler", "scheduler", "hash", "nt"), [], [], []));

    [Fact]
    public async Task Push_SecondRun_GetsTheIndexOfTheFirst()
    {
        await RunAsync();
        await RunAsync();

        Assert.Null(_received[0]);
        Assert.NotNull(_received[1]);
        Assert.True(_received[1]!.IsUnchangedFile("/a.txt", 3, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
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
}
