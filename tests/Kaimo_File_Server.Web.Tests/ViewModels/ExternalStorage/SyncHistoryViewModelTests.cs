using System.Security.Claims;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;
using Kaimo_File_Server.Core.Repositories.Identity;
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
/// need global SyncAdmin), run navigation, the delta tree with folder roll-ups and collapsed
/// folder actions, client-side filters, moves, problems and the inspector's path history.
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
    private bool _definitionExists = true;

    public SyncHistoryViewModelTests()
    {
        _store.Setup(s => s.ListRunsAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _runs.OrderByDescending(r => r.StartedAtUtc).ToList());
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
            _users.Object, _config.Object, NullLogger<SyncHistoryViewModel>.Instance);
    }

    private SyncRun AddRun(int minutesAgo, params SyncRunItem[] items)
    {
        var run = new SyncRun
        {
            SyncDefinitionId = _definition.Id,
            StartedAtUtc = DateTime.UtcNow.AddMinutes(-minutesAgo),
            Status = SyncRunStatus.Succeeded,
            DisplayName = "Fotos"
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
        _store.Verify(s => s.ListRunsAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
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
    public async Task Older_and_newer_navigate_between_runs()
    {
        var older = AddRun(60);
        var newest = AddRun(5);
        var vm = await LoadedAsync();

        Assert.True(vm.HasOlder);
        Assert.False(vm.HasNewer);
        await vm.SelectOlderAsync();
        Assert.Equal(older.Id, vm.SelectedRun!.Id);
        Assert.False(vm.HasOlder);
        await vm.SelectNewerAsync();
        Assert.Equal(newest.Id, vm.SelectedRun!.Id);
    }

    [Fact]
    public async Task Folder_rows_sum_their_descendants_and_sort_children_below_parents()
    {
        AddRun(5,
            Item("a/z.txt", SyncRunAction.Deleted),
            Item("a/b/y.txt", SyncRunAction.Changed),
            Item("a/b/x.txt", SyncRunAction.Created),
            Item("a b.txt", SyncRunAction.Created));

        var vm = await LoadedAsync();

        Assert.Equal(["a", "a/b", "a/b/x.txt", "a/b/y.txt", "a/z.txt", "a b.txt"], vm.Rows.Select(r => r.Path));
        var a = vm.Rows[0];
        Assert.Null(a.Item);
        Assert.True(a.IsFolder);
        Assert.Equal(new SyncChangeCounts(1, 1, 0, 1), a.Counts);
        Assert.Equal(new SyncChangeCounts(1, 1, 0, 0), vm.Rows[1].Counts);
        Assert.Equal([0, 1, 2, 2, 1, 0], vm.Rows.Select(r => r.Depth));
        Assert.Equal("x.txt", vm.Rows[2].Name);
    }

    [Fact]
    public async Task Folder_actions_collapse_into_one_row_unless_switched_off()
    {
        AddRun(5,
            Item("new", SyncRunAction.Created, folder: true),
            Item("new/1.txt", SyncRunAction.Created),
            Item("new/2.txt", SyncRunAction.Created),
            Item("new/3.txt", SyncRunAction.Changed));

        var vm = await LoadedAsync();

        Assert.True(vm.CollapseFolderActions);
        Assert.Equal(["new", "new/3.txt"], vm.Rows.Select(r => r.Path));
        Assert.Equal(2, vm.Rows[0].CollapsedCount);
        Assert.Equal(new SyncChangeCounts(3, 1, 0, 0), vm.Rows[0].Counts);

        vm.SetCollapseFolderActions(false);

        Assert.Equal(4, vm.Rows.Length);
        Assert.Equal(0, vm.Rows[0].CollapsedCount);
    }

    [Theory]
    [InlineData(SyncRunAction.Created)]
    [InlineData(SyncRunAction.Moved)]
    public async Task Nested_folder_actions_fold_into_the_outermost_folder(SyncRunAction action)
    {
        AddRun(5,
            Item("a", action, folder: true),
            Item("a/b", action, folder: true),
            Item("a/b/c.txt", action),
            Item("a/d.txt", action));

        var vm = await LoadedAsync();

        var row = Assert.Single(vm.Rows);
        Assert.Equal("a", row.Path);
        Assert.Equal(3, row.CollapsedCount);

        vm.SetCollapseFolderActions(false);

        Assert.Equal(["a", "a/b", "a/b/c.txt", "a/d.txt"], vm.Rows.Select(r => r.Path));
    }

    [Fact]
    public async Task A_deleted_folder_counts_its_former_content()
    {
        AddRun(5, Item("old", SyncRunAction.Deleted, folder: true, childCount: 5));

        var vm = await LoadedAsync();

        Assert.Equal(new SyncChangeCounts(0, 0, 0, 6), Assert.Single(vm.Rows).Counts);
        Assert.Equal(new SyncChangeCounts(0, 0, 0, 6), vm.Totals);
    }

    [Fact]
    public async Task A_moved_folder_is_not_counted_twice_with_its_moved_children()
    {
        AddRun(5,
            new SyncRunItem { Path = "bilder", OldPath = "fotos", Action = SyncRunAction.Moved, IsDirectory = true, ChildCount = 2, Direction = SyncRunDirection.ToLocal },
            new SyncRunItem { Path = "bilder/1.jpg", OldPath = "fotos/1.jpg", Action = SyncRunAction.Moved, Direction = SyncRunDirection.ToLocal },
            new SyncRunItem { Path = "bilder/2.jpg", OldPath = "fotos/2.jpg", Action = SyncRunAction.Moved, Direction = SyncRunDirection.ToLocal });

        var vm = await LoadedAsync();

        var folder = Assert.Single(vm.Rows);
        Assert.Equal(2, folder.CollapsedCount);
        Assert.Equal(new SyncChangeCounts(0, 0, 3, 0), folder.Counts);
        Assert.Equal(new SyncChangeCounts(0, 0, 3, 0), vm.Totals);
        Assert.False(vm.IsInMovedFolder(vm.Moves.Single(m => m.Path == "bilder")));
        Assert.True(vm.IsInMovedFolder(vm.Moves.Single(m => m.Path == "bilder/1.jpg")));
    }

    [Fact]
    public async Task Filters_by_action_direction_and_path()
    {
        AddRun(5,
            Item("docs/a.txt", SyncRunAction.Created, SyncRunDirection.ToRemote),
            Item("docs/b.txt", SyncRunAction.Changed, SyncRunDirection.ToLocal),
            Item("pics/c.jpg", SyncRunAction.Deleted, SyncRunDirection.ToLocal));
        var vm = await LoadedAsync();

        vm.ToggleAction(SyncRunAction.Changed);
        Assert.DoesNotContain(vm.Rows, r => r.Path == "docs/b.txt");
        Assert.False(vm.IsActionShown(SyncRunAction.Changed));
        vm.ToggleAction(SyncRunAction.Changed);

        vm.SetDirection(SyncRunDirection.ToLocal);
        Assert.Equal(["docs", "docs/b.txt", "pics", "pics/c.jpg"], vm.Rows.Select(r => r.Path));
        vm.SetDirection(null);

        vm.SetPathFilter("PICS");
        Assert.Equal(["pics", "pics/c.jpg"], vm.Rows.Select(r => r.Path));
    }

    [Fact]
    public async Task Failures_go_to_problems_grouped_by_operation_and_reason()
    {
        AddRun(5,
            Item("ok.txt", SyncRunAction.Created),
            new SyncRunItem { Path = "a.txt", Action = SyncRunAction.Failed, FailureOperation = SyncFailureOperation.Upload, Reason = "quota" },
            new SyncRunItem { Path = "b.txt", Action = SyncRunAction.Failed, FailureOperation = SyncFailureOperation.Upload, Reason = "quota" },
            new SyncRunItem { Path = "c.txt", Action = SyncRunAction.Failed, FailureOperation = SyncFailureOperation.Download, Reason = "gone" });

        var vm = await LoadedAsync();

        Assert.Equal("ok.txt", Assert.Single(vm.Rows).Path);
        Assert.Equal(2, vm.Problems.Count);
        Assert.Equal(["a.txt", "b.txt"], vm.Problems[0].Items.Select(i => i.Path));
        Assert.Equal(SyncFailureOperation.Upload, vm.Problems[0].Operation);
        Assert.Equal("quota", vm.Problems[0].Reason);
    }

    [Fact]
    public async Task Moves_lists_moved_rows()
    {
        AddRun(5,
            new SyncRunItem { Path = "b/x.txt", OldPath = "a/x.txt", Action = SyncRunAction.Moved, MoveConfidence = SyncMoveConfidence.Guessed },
            Item("c.txt", SyncRunAction.Created));

        var vm = await LoadedAsync();

        Assert.Equal("a/x.txt", Assert.Single(vm.Moves).OldPath);
    }

    [Fact]
    public async Task Selecting_a_move_hidden_by_the_filter_still_opens_it_in_the_inspector()
    {
        var move = new SyncRunItem { Path = "b/x.txt", OldPath = "a/x.txt", Action = SyncRunAction.Moved };
        AddRun(5, move);
        var vm = await LoadedAsync();
        vm.ToggleAction(SyncRunAction.Moved);

        await vm.SelectItemAsync(vm.Moves[0]);

        Assert.Equal("x.txt", vm.SelectedRow!.Name);
        Assert.Same(vm.Moves[0], vm.SelectedRow.Item);
        _store.Verify(s => s.GetPathHistoryAsync(_definition.Id, "b/x.txt", 20, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Selecting_a_row_loads_the_path_history_of_the_definition()
    {
        AddRun(5, Item("docs/a.txt", SyncRunAction.Changed));
        var vm = await LoadedAsync();

        await vm.SelectRowAsync(vm.Rows.Single(r => r.Path == "docs/a.txt"));

        Assert.Equal("docs/a.txt", vm.SelectedRow!.Path);
        _store.Verify(s => s.GetPathHistoryAsync(_definition.Id, "docs/a.txt", 20, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Selecting_a_synthesized_folder_row_queries_no_history()
    {
        AddRun(5, Item("docs/a.txt", SyncRunAction.Changed));
        var vm = await LoadedAsync();

        await vm.SelectRowAsync(vm.Rows.Single(r => r.Path == "docs"));

        Assert.Empty(vm.PathHistory);
        _store.Verify(s => s.GetPathHistoryAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Switching_runs_clears_the_selection()
    {
        AddRun(60, Item("a.txt", SyncRunAction.Created));
        AddRun(5, Item("b.txt", SyncRunAction.Created));
        var vm = await LoadedAsync();
        await vm.SelectRowAsync(vm.Rows[0]);

        await vm.SelectOlderAsync();

        Assert.Null(vm.SelectedRow);
        Assert.Equal("a.txt", Assert.Single(vm.Rows).Path);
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

    [Fact]
    public void ChangeCounts_TotalAndCountOf_ReadEachActionAndIgnoreFailed()
    {
        var counts = new SyncChangeCounts(Created: 1, Changed: 2, Moved: 3, Deleted: 4);

        Assert.Equal(10, counts.Total);
        Assert.Equal(1, counts.CountOf(SyncRunAction.Created));
        Assert.Equal(2, counts.CountOf(SyncRunAction.Changed));
        Assert.Equal(3, counts.CountOf(SyncRunAction.Moved));
        Assert.Equal(4, counts.CountOf(SyncRunAction.Deleted));
        Assert.Equal(0, counts.CountOf(SyncRunAction.Failed));
        Assert.True(default(SyncChangeCounts).IsEmpty);
    }
}
