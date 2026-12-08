using System.Security.Claims;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Core.Services.ExternalStorage;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;
using Kaimo_File_Server.Web.Components.ViewModels;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.ExternalStorage;

/// <summary>
/// The full check of a push sync: the detail view shows when the index was last verified against
/// the remote and when that is due again, and "Run full check" makes the next run list the remote
/// completely.
/// </summary>
public class ExternalStorageSyncFullCheckTests
{
    private static readonly DateTime Scanned = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
    private readonly User _admin = new(Guid.NewGuid(), "Admin", "admin", "hash", "nt");
    private readonly ShareDefinition _share = new("projects", "/data/projects", isEnabled: true);
    private readonly Mock<ICloudSyncJobRunner> _jobRunner = new();
    private readonly SyncDefinition _definition;
    private string? _manifest;

    public ExternalStorageSyncFullCheckTests()
        => _definition = new SyncDefinition
        {
            ConnectionId = Guid.NewGuid(),
            LocalShareId = _share.Id,
            LocalPath = "docs",
            RemotePath = "/backup",
            Mode = SyncMode.Push
        };

    // The index of this sync's current local/remote pair, as a run stores it.
    private string IndexedManifest(string? target = null, DateTime? requestedAtUtc = null)
    {
        var manifest = new SyncManifest
        {
            Target = target ?? CloudSyncExecutionService.PushTarget(
                _definition.ConnectionId, _definition.RemotePath, _share.Id, _definition.LocalPath),
            FullScanAtUtc = Scanned,
            FullScanRequestedAtUtc = requestedAtUtc
        };
        manifest.RecordFile("docs/a.txt", 1, Scanned);
        return manifest.Serialize();
    }

    private static ExternalStorageSyncListItem Item(SyncDefinition definition, string? manifest)
        => new(definition, new SyncDefinitionRuntime { LastSyncManifest = manifest }, "projects", "Cloud");

    // ── Status shown in the detail view ──

    [Theory]
    [InlineData(SyncMode.Pull)]
    [InlineData(SyncMode.TwoWay)]
    public void Only_push_syncs_have_a_full_check_status(SyncMode mode)
    {
        _definition.Mode = mode;

        Assert.Null(ExternalStorageSyncViewModel.FullCheckStatus(Item(_definition, IndexedManifest())));
    }

    [Fact]
    public void An_indexed_push_shows_the_last_check_and_when_the_next_one_is_due()
    {
        _definition.AdvancedSettings = new CloudSyncAdvancedSettings { PushVerifyIntervalHours = 6 };

        var status = ExternalStorageSyncViewModel.FullCheckStatus(Item(_definition, IndexedManifest()));

        Assert.NotNull(status);
        Assert.False(status!.EveryRun);
        Assert.Equal(Scanned, status.LastUtc);
        Assert.Equal(Scanned.AddHours(6), status.NextUtc);
    }

    [Fact]
    public void Without_a_completed_check_the_next_run_is_the_full_check()
    {
        var status = ExternalStorageSyncViewModel.FullCheckStatus(Item(_definition, manifest: null));

        Assert.NotNull(status);
        Assert.Null(status!.LastUtc);
        Assert.Null(status.NextUtc);
    }

    [Fact]
    public void A_full_comparison_checks_on_every_run()
    {
        _definition.AdvancedSettings = new CloudSyncAdvancedSettings { PushComparison = PushComparisonMode.Full };

        var status = ExternalStorageSyncViewModel.FullCheckStatus(Item(_definition, IndexedManifest()));

        Assert.True(status!.EveryRun);
        Assert.Equal(Scanned, status.LastUtc);
        Assert.Null(status.NextUtc);
    }

    [Fact]
    public void A_requested_full_check_keeps_showing_the_last_one_and_runs_next()
    {
        var status = ExternalStorageSyncViewModel.FullCheckStatus(
            Item(_definition, IndexedManifest(requestedAtUtc: Scanned.AddHours(1))));

        Assert.Equal(Scanned, status!.LastUtc);
        Assert.Null(status.NextUtc);
    }

    [Fact]
    public void An_index_of_another_folder_pair_counts_as_never_checked()
    {
        // The remote folder was changed: the next run ignores that index and lists everything.
        var status = ExternalStorageSyncViewModel.FullCheckStatus(Item(_definition, IndexedManifest(target: "old")));

        Assert.Null(status!.LastUtc);
        Assert.Null(status.NextUtc);
    }

    // ── "Run full check" ──

    [Fact]
    public async Task A_full_check_marks_the_index_untrusted_and_queues_a_run()
    {
        _manifest = IndexedManifest();
        var vm = await LoadedAsync();

        await vm.RequestFullCheckAsync(_definition.Id);

        var header = SyncManifest.ReadPushHeader(_manifest);
        Assert.NotNull(header.FullScanRequestedAtUtc);
        Assert.Equal(Scanned, header.FullScanAtUtc);
        Assert.True(SyncManifest.Deserialize(_manifest)!.IsUnchangedFile("docs/a.txt", 1, Scanned));
        // A run already going finishes as it started; the full check then follows right after it.
        _jobRunner.Verify(runner => runner.EnqueueFollowUp(_share.Id, "docs", _admin.Id, It.IsAny<string>(), It.IsAny<string>()),
            Times.Once);
        _jobRunner.Verify(runner => runner.Enqueue(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Guid>(),
            It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task A_full_check_without_a_stored_index_just_queues_a_run()
    {
        var vm = await LoadedAsync();

        await vm.RequestFullCheckAsync(_definition.Id);

        Assert.Null(_manifest);
        // A run already going finishes as it started; the full check then follows right after it.
        _jobRunner.Verify(runner => runner.EnqueueFollowUp(_share.Id, "docs", _admin.Id, It.IsAny<string>(), It.IsAny<string>()),
            Times.Once);
        _jobRunner.Verify(runner => runner.Enqueue(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Guid>(),
            It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task A_full_check_is_only_offered_for_push_syncs()
    {
        _definition.Mode = SyncMode.TwoWay;
        _manifest = IndexedManifest();
        var vm = await LoadedAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => vm.RequestFullCheckAsync(_definition.Id));
        Assert.Equal(Scanned, SyncManifest.ReadFullScanAtUtc(_manifest));
        _jobRunner.VerifyNoOtherCalls();
    }

    private async Task<ExternalStorageSyncViewModel> LoadedAsync()
    {
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, _admin.Username)], "test");
        var authState = new Mock<AuthenticationStateProvider>();
        authState.Setup(a => a.GetAuthenticationStateAsync())
            .ReturnsAsync(new AuthenticationState(new ClaimsPrincipal(identity)));
        var contexts = new Mock<IUserContextFactory>();
        contexts.Setup(f => f.CreateByUsernameAsync(_admin.Username)).ReturnsAsync(new UserContext(_admin, [], [], []));

        var auth = new Mock<IManagementAuthService>();
        auth.Setup(a => a.GetAuthorizedShareIdsAnyAsync(It.IsAny<UserContext>(), It.IsAny<ManagementPermission>()))
            .ReturnsAsync(AuthorizedScopeResult.Unrestricted());
        auth.Setup(a => a.CanManageShareAsync(It.IsAny<UserContext>(), It.IsAny<Guid>(), It.IsAny<ManagementPermission>()))
            .ReturnsAsync(true);

        var shares = new Mock<IShareRepository>();
        shares.Setup(s => s.GetAllAsync()).ReturnsAsync([_share]);
        shares.Setup(s => s.GetByIdAsync(_share.Id)).ReturnsAsync(_share);

        var syncs = new Mock<ISyncDefinitionRepository>();
        syncs.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [new SyncDefinitionAdminEntry(_definition, null)]);
        syncs.Setup(s => s.GetAsync(_definition.Id, It.IsAny<CancellationToken>())).ReturnsAsync(_definition);
        syncs.Setup(s => s.GetManifestAsync(_definition.Id, It.IsAny<CancellationToken>())).ReturnsAsync(() => _manifest);
        // Only an atomic update may clear the scan time: a plain read-then-save races with a finishing run.
        syncs.Setup(s => s.UpdateManifestAsync(_definition.Id, It.IsAny<Func<string?, string?>>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, Func<string?, string?> update, CancellationToken _) =>
            {
                _manifest = update(_manifest);
                return Task.CompletedTask;
            });
        var connections = new Mock<IStorageConnectionRepository>();
        connections.Setup(c => c.GetAllAsync()).ReturnsAsync([]);
        var users = new Mock<IUserRepository>();
        users.Setup(u => u.GetAllAsync()).ReturnsAsync([_admin]);

        var vm = new ExternalStorageSyncViewModel(
            syncs.Object, connections.Object, shares.Object, Mock.Of<ILegacyCloudSyncMigrationService>(),
            auth.Object, contexts.Object, authState.Object, Mock.Of<IFileServiceFactory>(), _jobRunner.Object,
            Mock.Of<IStorageConnectionProviderCatalog>(), Mock.Of<IStorageDirectoryTargetResolver>(),
            Mock.Of<ICloudSyncOperationCoordinator>(), new CloudSyncSchedulerSignal(), users.Object,
            NullLogger<ExternalStorageSyncViewModel>.Instance);
        await vm.LoadAsync();
        Assert.Null(vm.ErrorMessage);
        return vm;
    }
}
