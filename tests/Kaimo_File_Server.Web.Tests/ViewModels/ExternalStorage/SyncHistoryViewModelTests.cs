using System.Security.Claims;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;
using Kaimo_File_Server.Web.Components.ViewModels;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.ExternalStorage;

/// <summary>
/// The sync history page: permission gate (same share scope as the sync list; deleted syncs
/// need global SyncAdmin), run selection (<c>.Runs.cs</c>), the delta tree (<c>.Tree.cs</c>,
/// <c>.Sort.cs</c>), the inspector (<c>.Inspector.cs</c>) and the deleted-syncs list.
/// </summary>
public partial class SyncHistoryViewModelTests
{
    private readonly User _admin = new(Guid.NewGuid(), "Admin", "admin", "hash", "nt");
    private readonly SyncDefinition _definition = new() { LocalShareId = Guid.NewGuid(), DisplayName = "Fotos" };
    private readonly List<SyncRun> _runs = [];
    private readonly Dictionary<Guid, List<SyncRunItem>> _items = new();
    private readonly Mock<ISyncRunRepository> _store = new();
    private readonly Mock<ISyncDefinitionRepository> _definitions = new();
    private readonly Mock<IManagementAuthService> _auth = new();
    private readonly Mock<IConfigRepository> _config = new();
    private readonly Mock<IUserRepository> _users = new();
    private readonly Mock<IShareRepository> _shares = new();
    private bool _definitionExists = true;

    public SyncHistoryViewModelTests()
    {
        _store.Setup(s => s.ListRunsAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, int take, bool onlyWithChanges, CancellationToken _) => _runs
                .Where(r => !onlyWithChanges || r.Kind != SyncRunKind.Run || r.TotalChanges + r.FailureCount > 0)
                .OrderByDescending(r => r.StartedAtUtc).Take(take).ToList());
        _store.Setup(s => s.GetItemsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => _items.GetValueOrDefault(id) ?? []);
        _store.Setup(s => s.GetPathHistoryAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _definitions.Setup(d => d.GetAsync(_definition.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _definitionExists ? _definition : null);
        _auth.Setup(a => a.GetAuthorizedShareIdsAnyAsync(It.IsAny<UserContext>(), ManagementPermission.SyncAdmin))
            .ReturnsAsync(AuthorizedScopeResult.Unrestricted());
        _auth.Setup(a => a.HasGlobalPermissionAsync(It.IsAny<UserContext>(), ManagementPermission.SyncAdmin))
            .ReturnsAsync(true);
        _config.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<int>()))
            .ReturnsAsync((string _, int fallback) => fallback);
        _users.Setup(u => u.GetAllAsync()).ReturnsAsync(() => [_admin]);
        _users.Setup(u => u.GetByIdAsync(_admin.Id)).ReturnsAsync(_admin);
    }

    private SyncHistoryViewModel CreateVm()
    {
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, _admin.Username)], "test");
        var authState = new Mock<AuthenticationStateProvider>();
        authState.Setup(a => a.GetAuthenticationStateAsync())
            .ReturnsAsync(new AuthenticationState(new ClaimsPrincipal(identity)));
        var contexts = new Mock<IUserContextFactory>();
        contexts.Setup(f => f.CreateByUsernameAsync(_admin.Username)).ReturnsAsync(new UserContext(_admin, [], [], []));
        return new SyncHistoryViewModel(
            _store.Object, _definitions.Object, _auth.Object, contexts.Object, authState.Object,
            _users.Object, _shares.Object, _config.Object, NullLogger<SyncHistoryViewModel>.Instance);
    }

    private SyncRun AddRun(int minutesAgo, params SyncRunItem[] items)
    {
        var run = new SyncRun
        {
            SyncDefinitionId = _definition.Id,
            StartedAtUtc = DateTime.UtcNow.AddMinutes(-minutesAgo),
            Status = SyncRunStatus.Succeeded,
            DisplayName = "Fotos",
            LocalShareId = _definition.LocalShareId,
            CreatedToLocal = items.Count(item => item.Action != SyncRunAction.Failed),
            FailureCount = items.Count(item => item.Action == SyncRunAction.Failed)
        };
        _runs.Add(run);
        foreach (var item in items)
            item.RunId = run.Id;
        _items[run.Id] = [.. items];
        return run;
    }

    private static SyncRunItem Item(string path, SyncRunAction action,
        SyncRunDirection direction = SyncRunDirection.ToLocal, bool folder = false, int? childCount = null)
        => new() { Path = path, Action = action, Direction = direction, IsDirectory = folder, ChildCount = childCount };

    private async Task<SyncHistoryViewModel> LoadedAsync()
    {
        var vm = CreateVm();
        await vm.LoadAsync(_definition.Id);
        return vm;
    }

    [Fact]
    public async Task Load_selects_the_newest_run_and_its_items()
    {
        AddRun(60, Item("old.txt", SyncRunAction.Created));
        var newest = AddRun(5, Item("new.txt", SyncRunAction.Created));

        var vm = await LoadedAsync();

        Assert.False(vm.IsDenied);
        Assert.Equal(newest.Id, vm.SelectedRun!.Id);
        Assert.Equal("new.txt", Assert.Single(vm.Rows).Path);
    }

    [Fact]
    public async Task Load_without_runs_has_no_selection()
    {
        var vm = await LoadedAsync();

        Assert.False(vm.IsDenied);
        Assert.Null(vm.SelectedRun);
        Assert.Empty(vm.Rows);
    }

    [Fact]
    public async Task Load_denies_a_sync_outside_the_actors_share_scope()
    {
        AddRun(5, Item("a.txt", SyncRunAction.Created));
        _auth.Setup(a => a.GetAuthorizedShareIdsAnyAsync(It.IsAny<UserContext>(), ManagementPermission.SyncAdmin))
            .ReturnsAsync(AuthorizedScopeResult.LimitedTo([Guid.NewGuid()]));

        var vm = await LoadedAsync();

        Assert.True(vm.IsDenied);
        Assert.Empty(vm.Runs);
        _store.Verify(s => s.ListRunsAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Load_of_a_deleted_sync_needs_global_sync_admin()
    {
        _definitionExists = false;
        AddRun(5, Item("a.txt", SyncRunAction.Created));
        _auth.Setup(a => a.HasGlobalPermissionAsync(It.IsAny<UserContext>(), ManagementPermission.SyncAdmin))
            .ReturnsAsync(false);

        var vm = await LoadedAsync();

        Assert.True(vm.IsDenied);
    }

    [Fact]
    public async Task Load_of_a_deleted_sync_shows_runs_and_the_deletion_record()
    {
        _definitionExists = false;
        AddRun(60, Item("a.txt", SyncRunAction.Created));
        var deletion = new SyncRun
        {
            SyncDefinitionId = _definition.Id, Kind = SyncRunKind.DefinitionDeleted,
            StartedAtUtc = DateTime.UtcNow, ActorUserId = _admin.Id, HasItemDetails = false
        };
        _runs.Add(deletion);

        var vm = await LoadedAsync();

        Assert.False(vm.IsDenied);
        Assert.Equal(deletion.Id, vm.DeletionRecord!.Id);
        Assert.Equal(SyncRunKind.Run, Assert.Single(vm.Runs).Kind);
        Assert.Equal("Admin", vm.DeletedByName);
    }

    [Fact]
    public async Task Deleted_syncs_need_global_sync_admin()
    {
        _auth.Setup(a => a.HasGlobalPermissionAsync(It.IsAny<UserContext>(), ManagementPermission.SyncAdmin))
            .ReturnsAsync(false);
        var vm = CreateVm();

        await vm.LoadDeletedAsync();

        Assert.True(vm.IsDenied);
        _store.Verify(s => s.ListDeletedSyncsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Deleted_syncs_show_who_deleted_them_and_the_retention()
    {
        var record = new SyncRun { Kind = SyncRunKind.DefinitionDeleted, ActorUserId = _admin.Id, DisplayName = "Old" };
        _store.Setup(s => s.ListDeletedSyncsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([record]);
        var vm = CreateVm();

        await vm.LoadDeletedAsync();

        var entry = Assert.Single(vm.DeletedSyncs);
        Assert.Equal("Admin", entry.DeletedBy);
        Assert.Equal(SyncRunJanitor.DefaultItemRetentionDays, vm.ItemRetentionDays);
        Assert.Equal(SyncRunJanitor.DefaultRunRetentionDays, vm.RunRetentionDays);
    }

    [Fact]
    public async Task Saving_the_retention_writes_both_values()
    {
        var vm = CreateVm();
        await vm.LoadDeletedAsync();
        vm.ItemRetentionDays = 30;
        vm.RunRetentionDays = 0;

        Assert.True(await vm.SaveRetentionAsync());

        _config.Verify(c => c.SetAsync(SyncRunJanitor.ItemRetentionDaysConfigKey, 30), Times.Once);
        _config.Verify(c => c.SetAsync(SyncRunJanitor.RunRetentionDaysConfigKey, 0), Times.Once);
    }

    [Fact]
    public async Task Saving_a_negative_retention_is_rejected()
    {
        var vm = CreateVm();
        await vm.LoadDeletedAsync();
        vm.ItemRetentionDays = -1;

        Assert.False(await vm.SaveRetentionAsync());

        Assert.NotNull(vm.ErrorMessage);
        _config.Verify(c => c.SetAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task Saving_a_retention_beyond_the_maximum_is_rejected()
    {
        var vm = CreateVm();
        await vm.LoadDeletedAsync();
        vm.RunRetentionDays = SyncRunJanitor.MaxRetentionDays + 1;

        Assert.False(await vm.SaveRetentionAsync());

        Assert.NotNull(vm.ErrorMessage);
        _config.Verify(c => c.SetAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task Saving_the_retention_checks_the_permission_again()
    {
        // The permission lookup failed while loading: the page must not fall open.
        _auth.Setup(a => a.HasGlobalPermissionAsync(It.IsAny<UserContext>(), ManagementPermission.SyncAdmin))
            .ThrowsAsync(new TimeoutException());
        var vm = CreateVm();
        await vm.LoadDeletedAsync();

        Assert.False(await vm.SaveRetentionAsync());

        _config.Verify(c => c.SetAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task Saving_the_retention_is_refused_once_the_permission_is_gone()
    {
        var vm = CreateVm();
        await vm.LoadDeletedAsync();
        _auth.Setup(a => a.HasGlobalPermissionAsync(It.IsAny<UserContext>(), ManagementPermission.SyncAdmin))
            .ReturnsAsync(false);

        Assert.False(await vm.SaveRetentionAsync());

        Assert.True(vm.IsDenied);
        _config.Verify(c => c.SetAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }
}
