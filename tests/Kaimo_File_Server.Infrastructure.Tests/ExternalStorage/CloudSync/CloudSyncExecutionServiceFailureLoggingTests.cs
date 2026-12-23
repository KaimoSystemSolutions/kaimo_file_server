using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security.Credentials;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Core.Services.ExternalStorage;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Web.Services.Credentials;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using Kaimo_File_Server.Infrastructure.ExternalStorage.Cloud;
using Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;

namespace Kaimo_File_Server.Infrastructure.Tests.ExternalStorage.CloudSync;

/// <summary>
/// A run that completes with failed items reports them in the log as well: the status page only
/// keeps the first few, and a file that could not be copied must be traceable afterwards.
/// </summary>
public sealed class CloudSyncExecutionServiceFailureLoggingTests
{
    private readonly ScopeRecordingLogger<CloudSyncExecutionService> _logger = new();
    private SyncDefinition? _definition;
    private StorageConnection? _connection;

    private readonly Mock<ISyncDefinitionRepository> _definitions = new();

    private Task<CloudSyncExecutionResult> RunWithFailuresAsync(params SyncFailure[] itemFailures)
        => RunAsync(null, itemFailures);

    /// <param name="sessionProvider">A protocol provider whose session the run opens; null = legacy cloud connection.</param>
    private async Task<CloudSyncExecutionResult> RunAsync(IStorageConnectionProvider? sessionProvider, params SyncFailure[] itemFailures)
    {
        var share = new ShareDefinition("docs", "/data/docs");
        share.CloudSettings.Folders["projects"] = new SyncedFolder(
            "google", new Dictionary<string, string>(), "/remote") { Mode = SyncMode.Pull };
        var definition = new SyncDefinition
        {
            ConnectionId = Guid.NewGuid(),
            LocalShareId = share.Id,
            LocalPath = "projects",
            RemotePath = "/remote",
            Mode = SyncMode.Pull,
            DisplayName = "Projects"
        };
        _definition = definition;
        var storageConnection = new StorageConnection
        {
            Id = definition.ConnectionId,
            ProviderId = "google",
            Name = "Google test",
            State = StorageConnectionState.Ready
        };
        _connection = storageConnection;
        var vault = new DataProtectionCredentialVault(new EphemeralDataProtectionProvider());
        storageConnection.EncryptedCredentialPayload = vault.ProtectConnectionCredentials(
            storageConnection, new Dictionary<string, string>());

        var shares = new Mock<IShareRepository>();
        shares.Setup(r => r.GetByIdAsync(share.Id)).ReturnsAsync(share);
        shares.Setup(r => r.UpdateCloudSyncRuntimeStateAsync(
                share.Id, "projects", It.IsAny<DateTime?>(), It.IsAny<IReadOnlyDictionary<string, string>>()))
            .ReturnsAsync(true);
        var connection = new Mock<ICloudConnection>();
        connection.Setup(c => c.SyncAsync(
                It.IsAny<IFileService>(), It.IsAny<UserContext>(), "/remote", "projects", SyncMode.Pull,
                It.IsAny<CloudSyncTransferOptions?>(), It.IsAny<SyncManifest?>(), It.IsAny<Action<string?, int>?>(),
                It.IsAny<ICollection<SyncFailure>?>(), It.IsAny<CancellationToken>()))
            .Callback((IFileService _, UserContext _, string _, string _, SyncMode _, CloudSyncTransferOptions? _,
                SyncManifest? _, Action<string?, int>? _, ICollection<SyncFailure>? failures, CancellationToken _) =>
            {
                foreach (SyncFailure failure in itemFailures)
                    failures!.Add(failure);
            })
            .ReturnsAsync((SyncManifest?)null);
        var providers = new Mock<ICloudProviderFactory>();
        providers.Setup(f => f.CreateOrLoad(share.Id, It.IsAny<SyncedFolder>())).Returns(connection.Object);
        var files = new Mock<IFileServiceFactory>();
        files.Setup(f => f.CreateForSyncRun(It.IsAny<ShareDefinition>())).Returns(Mock.Of<IFileService>());
        var definitions = _definitions;
        definitions.Setup(r => r.GetBySharePathAsync(share.Id, "projects", It.IsAny<CancellationToken>()))
            .ReturnsAsync(definition);
        var connections = new Mock<IStorageConnectionRepository>();
        connections.Setup(r => r.GetAsync(storageConnection.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storageConnection);

        var sut = new CloudSyncExecutionService(
            shares.Object, definitions.Object, connections.Object, vault,
            Mock.Of<ILegacyCloudSyncMigrationService>(), providers.Object, files.Object,
            new InMemoryCloudSyncOperationCoordinator(TimeProvider.System),
            storageProviderCatalog: sessionProvider is null ? null : Catalog(sessionProvider),
            logger: _logger);
        var actor = new UserContext(new User(Guid.NewGuid(), "Admin", "admin", "hash", "nt"), [], [], []);

        return await sut.RunAsync(share.Id, "projects", actor);
    }

    private static IStorageConnectionProviderCatalog Catalog(IStorageConnectionProvider provider)
    {
        var catalog = new Mock<IStorageConnectionProviderCatalog>();
        catalog.Setup(c => c.GetRequired(It.IsAny<string>())).Returns(provider);
        return catalog.Object;
    }

    private IReadOnlyList<string> Warnings
        => _logger.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToArray();

    [Fact]
    public async Task RunAsync_FailedItem_IsLoggedWithPathOperationAndReason()
    {
        var result = await RunWithFailuresAsync(new SyncFailure(
            "users/Remuxen.mp4", SyncFailureOperation.Download,
            "The protocol helper failed with exit code 1: NT_STATUS_DISK_FULL"));

        Assert.Equal(CloudSyncExecutionResult.CompletedWithErrors, result);
        string warning = Assert.Single(Warnings);
        Assert.Contains("users/Remuxen.mp4", warning);
        Assert.Contains("Download", warning);
        Assert.Contains("NT_STATUS_DISK_FULL", warning);
    }

    [Fact]
    public async Task RunAsync_WithoutFailures_LogsNoWarning()
    {
        var result = await RunWithFailuresAsync();

        Assert.Equal(CloudSyncExecutionResult.Completed, result);
        Assert.Empty(Warnings);
    }

    [Fact]
    public async Task RunAsync_ManyFailures_CapsTheLogAndReportsTheRest()
    {
        // A dead target can fail every file of a huge tree; the log must not get one line per file.
        SyncFailure[] failures = Enumerable.Range(0, 105)
            .Select(i => new SyncFailure($"f{i}", SyncFailureOperation.Download, "failed"))
            .ToArray();

        await RunWithFailuresAsync(failures);

        Assert.Equal(101, Warnings.Count);
        Assert.Contains(" 5 more", Warnings[^1]);
    }

    [Fact]
    public async Task RunAsync_LogsInsideTheRun_CarrySyncConnectionAndRunCorrelation()
    {
        await RunWithFailuresAsync(new SyncFailure("a.txt", SyncFailureOperation.Download, "failed"));

        var warning = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Warning);
        var values = Assert.IsType<LogCorrelation>(warning.Correlation).Values;
        Assert.Equal(LogCorrelation.Format(_definition!.Id), values[LogCorrelation.Sync]);
        Assert.Equal("Projects", values[LogCorrelation.NameKey(LogCorrelation.Sync)]);
        Assert.Equal(LogCorrelation.Format(_connection!.Id), values[LogCorrelation.Connection]);
        Assert.Equal("Google test", values[LogCorrelation.NameKey(LogCorrelation.Connection)]);
        Assert.True(Guid.TryParse(values[LogCorrelation.Run], out _));
        Assert.Equal("pull", values[LogCorrelation.Operation]);
        Assert.Null(_logger.CurrentCorrelation);
    }

    // Even a quiet, successful run leaves a start and a finish line, so the log can be searched
    // for every run of a sync, not only for the failing ones.
    [Fact]
    public async Task RunAsync_LogsOneStartAndOneFinishLineInsideTheRunCorrelation()
    {
        await RunWithFailuresAsync(new SyncFailure("a.txt", SyncFailureOperation.Download, "failed"));

        var information = _logger.Entries.Where(e => e.Level == LogLevel.Information).ToArray();
        Assert.Equal(2, information.Length);
        Assert.StartsWith("Sync Projects started: Pull between docs/projects and Google test:/remote", information[0].Message);
        Assert.StartsWith("Sync Projects finished as PartiallyFailed after ", information[1].Message);
        Assert.Contains("1 failed", information[1].Message);
        Assert.All(information, e => Assert.Equal(
            LogCorrelation.Format(_definition!.Id), e.Correlation!.Values[LogCorrelation.Sync]));
        Assert.Equal(information[0].Correlation!.Values[LogCorrelation.Run], information[1].Correlation!.Values[LogCorrelation.Run]);
    }

    // Protocol providers (SFTP) connect when the session opens: a refused connection is a failed
    // run like any other, recorded on the sync and bracketed by the run's start and finish line.
    [Fact]
    public async Task RunAsync_SessionOpenFailure_IsRecordedAndLoggedInsideTheRunCorrelation()
    {
        var provider = new Mock<IStorageConnectionProvider>();
        provider.SetupGet(p => p.Capabilities)
            .Returns(StorageProviderCapabilities.Sync | StorageProviderCapabilities.DirectFileAccess);
        provider.SetupGet(p => p.DisplayName).Returns("SFTP");
        provider.Setup(p => p.OpenSessionAsync(It.IsAny<StorageConnection>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Connection refused"));

        var exception = await Assert.ThrowsAsync<IOException>(() => RunAsync(provider.Object));

        _definitions.Verify(r => r.MarkFailedAsync(
            _definition!.Id, It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        var information = _logger.Entries.Where(e => e.Level == LogLevel.Information).ToArray();
        Assert.Equal(2, information.Length);
        Assert.StartsWith("Sync Projects started: ", information[0].Message);
        Assert.StartsWith("Sync Projects finished as Failed after ", information[1].Message);
        Assert.All(information, e => Assert.Equal(
            LogCorrelation.Format(_definition!.Id), e.Correlation!.Values[LogCorrelation.Sync]));

        // The reason belongs to the run as well: filtering the log by a failed sync must show it.
        var error = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
        Assert.StartsWith("Sync Projects failed", error.Message);
        Assert.Equal(information[0].Correlation!.Values[LogCorrelation.Run], error.Correlation!.Values[LogCorrelation.Run]);
        Assert.True(CloudSyncExecutionService.IsLoggedInRun(exception));
        Assert.Null(_logger.CurrentCorrelation);
    }
}
