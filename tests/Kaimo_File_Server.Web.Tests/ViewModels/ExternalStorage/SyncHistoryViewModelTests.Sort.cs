using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Web.Components.ViewModels;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.ExternalStorage;

/// <summary>
/// Column sorting of the delta tree: the same three-step cycle as the file browser
/// (descending, ascending, off) and sorting per hierarchy level, so every row stays below its folder.
/// </summary>
public partial class SyncHistoryViewModelTests
{
    private static SyncRunItem Sized(string path, SyncRunAction action, long? before, long? after,
        SyncRunDirection direction = SyncRunDirection.ToLocal)
        => new() { Path = path, Action = action, Direction = direction, SizeBefore = before, SizeAfter = after };

    [Fact]
    public async Task ToggleSort_cycles_descending_ascending_off_like_the_file_browser()
    {
        AddRun(5, Item("a.txt", SyncRunAction.Created));
        var vm = await LoadedAsync();

        Assert.Null(vm.SortColumn);

        vm.ToggleSort(SyncTreeColumn.Size);
        Assert.Equal(SyncTreeColumn.Size, vm.SortColumn);
        Assert.True(vm.SortDescending);

        vm.ToggleSort(SyncTreeColumn.Size);
        Assert.Equal(SyncTreeColumn.Size, vm.SortColumn);
        Assert.False(vm.SortDescending);

        vm.ToggleSort(SyncTreeColumn.Size);
        Assert.Null(vm.SortColumn);

        vm.ToggleSort(SyncTreeColumn.Size);
        vm.ToggleSort(SyncTreeColumn.Name);
        Assert.Equal(SyncTreeColumn.Name, vm.SortColumn);
        Assert.True(vm.SortDescending);
    }

    [Fact]
    public async Task Sorting_orders_siblings_per_level_and_keeps_children_below_their_folder()
    {
        AddRun(5,
            Sized("a/small.txt", SyncRunAction.Created, null, 10),
            Sized("a/big.txt", SyncRunAction.Created, null, 900),
            Sized("z.txt", SyncRunAction.Created, null, 500),
            Sized("m.txt", SyncRunAction.Created, null, 50));
        var vm = await LoadedAsync();

        vm.ToggleSort(SyncTreeColumn.Size);

        // "a" sorts by the sum of its files (910).
        Assert.Equal(["a", "a/big.txt", "a/small.txt", "z.txt", "m.txt"], vm.Rows.Select(r => r.Path));

        vm.ToggleSort(SyncTreeColumn.Size);

        Assert.Equal(["m.txt", "z.txt", "a", "a/small.txt", "a/big.txt"], vm.Rows.Select(r => r.Path));
        Assert.Equal([0, 0, 0, 1, 1], vm.Rows.Select(r => r.Depth));
    }

    [Fact]
    public async Task Sorting_off_restores_the_name_order()
    {
        AddRun(5,
            Sized("b.txt", SyncRunAction.Created, null, 1),
            Sized("a.txt", SyncRunAction.Created, null, 2));
        var vm = await LoadedAsync();

        vm.ToggleSort(SyncTreeColumn.Size);
        Assert.Equal(["a.txt", "b.txt"], vm.Rows.Select(r => r.Path));

        vm.ToggleSort(SyncTreeColumn.Size);
        vm.ToggleSort(SyncTreeColumn.Size);

        Assert.Equal(["a.txt", "b.txt"], vm.Rows.Select(r => r.Path));
    }

    [Fact]
    public async Task Change_sort_uses_the_action_order_and_ties_fall_back_to_the_name()
    {
        AddRun(5,
            Item("d.txt", SyncRunAction.Deleted),
            Item("e.txt", SyncRunAction.Moved),
            Item("c.txt", SyncRunAction.Created),
            Item("b.txt", SyncRunAction.Changed),
            Item("a.txt", SyncRunAction.Created),
            Failure("f.txt"));
        var vm = await LoadedAsync();

        vm.ToggleSort(SyncTreeColumn.Change);
        vm.ToggleSort(SyncTreeColumn.Change);

        // Same order as the filter buttons: failed, created, changed, moved, deleted.
        Assert.Equal(["f.txt", "a.txt", "c.txt", "b.txt", "e.txt", "d.txt"], vm.Rows.Select(r => r.Path));
    }

    [Fact]
    public async Task Size_sort_uses_the_new_size_or_the_old_one_of_a_deleted_file()
    {
        AddRun(5,
            Sized("changed.txt", SyncRunAction.Changed, 5000, 100),
            Sized("deleted.txt", SyncRunAction.Deleted, 700, null),
            Sized("created.txt", SyncRunAction.Created, null, 900));
        var vm = await LoadedAsync();

        vm.ToggleSort(SyncTreeColumn.Size);

        Assert.Equal(["created.txt", "deleted.txt", "changed.txt"], vm.Rows.Select(r => r.Path));
    }

    [Fact]
    public async Task Sorting_survives_a_filter_change()
    {
        AddRun(5,
            Sized("small.txt", SyncRunAction.Created, null, 1),
            Sized("big.txt", SyncRunAction.Created, null, 99),
            Sized("gone.txt", SyncRunAction.Deleted, 5, null));
        var vm = await LoadedAsync();
        vm.ToggleSort(SyncTreeColumn.Size);

        vm.ToggleAction(SyncRunAction.Created);

        Assert.Equal(["big.txt", "small.txt"], vm.Rows.Select(r => r.Path));
    }
}
