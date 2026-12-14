using Bunit;
using Kaimo_File_Server.Web.Components.Pages.ExternalStorage.Components;
using Kaimo_File_Server.Web.Components.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Kaimo_File_Server.Core.Domain;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.ExternalStorage;

/// <summary>Selection in the delta tree and the path history of the selected entry.</summary>
public partial class SyncHistoryViewModelTests
{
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
    public async Task Selecting_the_selected_row_again_closes_its_details()
    {
        AddRun(5, Item("a.txt", SyncRunAction.Changed));
        var vm = await LoadedAsync();
        await vm.SelectRowAsync(vm.Rows[0]);
        Assert.True(vm.IsSelected(vm.Rows[0]));

        await vm.SelectRowAsync(vm.Rows[0]);

        Assert.Null(vm.SelectedRow);
        Assert.False(vm.IsSelected(vm.Rows[0]));
    }

    [Fact]
    public async Task Selecting_a_folder_that_only_holds_changes_toggles_it_instead()
    {
        AddRun(5, Item("docs/a.txt", SyncRunAction.Changed));
        var vm = await LoadedAsync();

        await vm.SelectRowAsync(vm.Rows.Single(r => r.Path == "docs"));

        Assert.Null(vm.SelectedRow);
        Assert.Equal(["docs"], vm.Rows.Select(r => r.Path));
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
    public async Task Inspector_names_differences_the_rounded_values_hide()
    {
        var item = Item("a.bin", SyncRunAction.Changed);
        (item.SizeBefore, item.SizeAfter) = (10 * 1024 * 1024, 10 * 1024 * 1024 + 3);
        item.ModifiedBeforeUtc = new DateTime(2026, 12, 14, 10, 0, 10, DateTimeKind.Utc);
        item.ModifiedAfterUtc = item.ModifiedBeforeUtc.Value.AddSeconds(12);
        AddRun(5, item);
        await using var ctx = PageContext();
        var vm = ctx.Services.GetRequiredService<SyncHistoryViewModel>();
        await vm.LoadAsync(_definition.Id);
        await vm.SelectRowAsync(vm.Rows[0]);

        var inspector = ctx.Render<SyncRunInspector>(p => p.Add(x => x.VM, vm));

        Assert.Contains("(+3 B)", inspector.Markup);
        Assert.Contains("(+12 s)", inspector.Markup);
    }

    [Fact]
    public async Task Inspector_shows_unchanged_values_without_a_difference()
    {
        var item = Item("a.bin", SyncRunAction.Changed);
        (item.SizeBefore, item.SizeAfter) = (2048, 2048);
        item.ModifiedBeforeUtc = item.ModifiedAfterUtc = new DateTime(2026, 12, 14, 10, 0, 10, DateTimeKind.Utc);
        AddRun(5, item);
        await using var ctx = PageContext();
        var vm = ctx.Services.GetRequiredService<SyncHistoryViewModel>();
        await vm.LoadAsync(_definition.Id);
        await vm.SelectRowAsync(vm.Rows[0]);

        var inspector = ctx.Render<SyncRunInspector>(p => p.Add(x => x.VM, vm));

        Assert.Empty(inspector.FindAll(".before-after"));
    }
}
