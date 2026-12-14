using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Web.Components.ViewModels;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.ExternalStorage;

/// <summary>The run strip: only runs with changes by default, one page of bars, stepping through runs.</summary>
public partial class SyncHistoryViewModelTests
{
    [Fact]
    public async Task Older_and_newer_navigate_between_runs()
    {
        var older = AddRun(60, Item("a.txt", SyncRunAction.Created));
        var newest = AddRun(5, Item("b.txt", SyncRunAction.Created));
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
    public async Task Runs_without_changes_are_left_out_until_the_filter_is_switched_off()
    {
        var changed = AddRun(60, Item("a.txt", SyncRunAction.Created));
        var idle = AddRun(5);

        var vm = await LoadedAsync();

        Assert.True(vm.OnlyRunsWithChanges);
        Assert.True(vm.CanFilterRuns);
        Assert.Equal([changed.Id], vm.Runs.Select(r => r.Id));
        Assert.Equal(changed.Id, vm.SelectedRun!.Id);

        await vm.SetOnlyRunsWithChangesAsync(false);

        Assert.Equal([idle.Id, changed.Id], vm.Runs.Select(r => r.Id));
        Assert.Equal(changed.Id, vm.SelectedRun!.Id);   // still listed: the selection stays

        await vm.SelectNewerAsync();
        await vm.SetOnlyRunsWithChangesAsync(true);

        Assert.Equal(changed.Id, vm.SelectedRun!.Id);   // the idle run is gone from the list
    }

    [Fact]
    public async Task Without_any_change_all_runs_are_listed_and_the_filter_is_off()
    {
        AddRun(60);
        var newest = AddRun(5);

        var vm = await LoadedAsync();

        Assert.False(vm.OnlyRunsWithChanges);
        Assert.False(vm.CanFilterRuns);
        Assert.Equal(2, vm.Runs.Count);
        Assert.Equal(newest.Id, vm.SelectedRun!.Id);
    }

    [Fact]
    public async Task The_strip_shows_the_page_of_the_selected_run_oldest_first()
    {
        for (int i = 0; i < SyncHistoryViewModel.StripSize + 2; i++)
            AddRun(i * 60 + 5, Item("a.txt", SyncRunAction.Created));
        var vm = await LoadedAsync();

        var strip = vm.StripRuns;
        Assert.Equal(SyncHistoryViewModel.StripSize, strip.Length);
        Assert.Equal(vm.SelectedRun!.Id, strip[^1].Id);
        Assert.Equal(strip.OrderBy(r => r.StartedAtUtc), strip);

        await vm.SelectRunAsync(strip[0].Id);
        Assert.Equal(strip, vm.StripRuns);
        await vm.SelectOlderAsync();

        Assert.Equal(2, vm.StripRuns.Length);
        Assert.Equal(vm.SelectedRun!.Id, vm.StripRuns[^1].Id);
    }

    [Fact]
    public async Task The_share_name_of_the_run_is_resolved_for_the_folder_link()
    {
        _shares.Setup(s => s.GetByIdAsync(_definition.LocalShareId))
            .ReturnsAsync(new ShareDefinition("Projekte", "/data/projekte"));
        AddRun(5, Item("a.txt", SyncRunAction.Created));

        var vm = await LoadedAsync();

        Assert.Equal("Projekte", vm.ShareName);
    }

    [Fact]
    public async Task A_deleted_sync_without_runs_still_names_its_share()
    {
        _definitionExists = false;
        _shares.Setup(s => s.GetByIdAsync(_definition.LocalShareId))
            .ReturnsAsync(new ShareDefinition("Projekte", "/data/projekte"));
        _runs.Add(new SyncRun { SyncDefinitionId = _definition.Id, Kind = SyncRunKind.DefinitionDeleted, LocalShareId = _definition.LocalShareId });

        var vm = await LoadedAsync();

        Assert.Null(vm.SelectedRun);
        Assert.Equal("Projekte", vm.ShareName);
    }

    [Fact]
    public async Task A_removed_share_leaves_the_history_readable()
    {
        AddRun(5, Item("a.txt", SyncRunAction.Created));

        var vm = await LoadedAsync();

        Assert.Null(vm.ShareName);
        Assert.Single(vm.Rows);
    }

    [Fact]
    public async Task A_slow_run_never_replaces_the_changes_of_a_run_selected_later()
    {
        var oldest = AddRun(90, Item("oldest.txt", SyncRunAction.Created));
        var slow = AddRun(60, Item("slow.txt", SyncRunAction.Created));
        AddRun(5, Item("newest.txt", SyncRunAction.Created));
        var vm = await LoadedAsync();
        var slowItems = new TaskCompletionSource<IReadOnlyList<SyncRunItem>>();
        _store.Setup(s => s.GetItemsAsync(slow.Id, It.IsAny<CancellationToken>())).Returns(slowItems.Task);

        var first = vm.SelectOlderAsync();
        await vm.SelectOlderAsync();
        slowItems.SetResult(_items[slow.Id]);
        await first;

        Assert.Equal(oldest.Id, vm.SelectedRun!.Id);
        Assert.Equal("oldest.txt", Assert.Single(vm.Rows).Path);
    }

    [Fact]
    public async Task A_slow_share_lookup_never_brings_back_a_run_selected_earlier()
    {
        var oldest = AddRun(90, Item("oldest.txt", SyncRunAction.Created));
        var moved = AddRun(60, Item("moved.txt", SyncRunAction.Created));
        moved.LocalShareId = Guid.NewGuid();
        AddRun(5, Item("newest.txt", SyncRunAction.Created));
        _shares.Setup(s => s.GetByIdAsync(_definition.LocalShareId)).ReturnsAsync(new ShareDefinition("Projekte", "/data/projekte"));
        var vm = await LoadedAsync();
        var lookup = new TaskCompletionSource<ShareDefinition?>();
        _shares.Setup(s => s.GetByIdAsync(moved.LocalShareId)).Returns(lookup.Task);

        var first = vm.SelectOlderAsync();
        await vm.SelectRunAsync(oldest.Id);
        lookup.SetResult(new ShareDefinition("Archiv", "/data/archiv"));
        await first;

        Assert.Equal(oldest.Id, vm.SelectedRun!.Id);
        Assert.Equal("Projekte", vm.ShareName);
        Assert.Equal("oldest.txt", Assert.Single(vm.Rows).Path);
    }
}
