using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Web.Components.ViewModels;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.ExternalStorage;

/// <summary>
/// The delta tree: folder sums, collapsible folders, merged single-child folder chains,
/// failures as rows of their own and the client-side filters.
/// </summary>
public partial class SyncHistoryViewModelTests
{
    private static SyncRunItem Failure(string path, SyncFailureOperation? operation = SyncFailureOperation.Upload, string reason = "quota")
        => new() { Path = path, Action = SyncRunAction.Failed, FailureOperation = operation, Reason = reason };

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
        Assert.True(a.HasChildren);
        Assert.False(a.IsCollapsed);
        Assert.Equal(new SyncChangeCounts(1, 1, 0, 1), a.Counts);
        Assert.Equal(new SyncChangeCounts(1, 1, 0, 0), vm.Rows[1].Counts);
        Assert.Equal([0, 1, 2, 2, 1, 0], vm.Rows.Select(r => r.Depth));
        Assert.Equal("x.txt", vm.Rows[2].Name);
        Assert.False(vm.Rows[2].HasChildren);
    }

    [Fact]
    public async Task Folders_collapse_and_expand()
    {
        AddRun(5, Item("a/x.txt", SyncRunAction.Created), Item("b.txt", SyncRunAction.Created));
        var vm = await LoadedAsync();

        vm.ToggleFolder(vm.Rows[0]);

        Assert.Equal(["a", "b.txt"], vm.Rows.Select(r => r.Path));
        Assert.True(vm.Rows[0].IsCollapsed);
        Assert.Equal(1, vm.Rows[0].Inside);

        vm.ToggleFolder(vm.Rows[0]);

        Assert.Equal(["a", "a/x.txt", "b.txt"], vm.Rows.Select(r => r.Path));
    }

    [Fact]
    public async Task Folders_with_a_single_subfolder_are_merged_into_one_row()
    {
        AddRun(5,
            Item("archive/new/clients/a.txt", SyncRunAction.Created),
            Item("archive/new/clients/b.txt", SyncRunAction.Created));
        var vm = await LoadedAsync();

        var folder = vm.Rows[0];
        Assert.Equal("archive/new/clients", folder.Path);
        Assert.Equal("archive / new / ", folder.Prefix);
        Assert.Equal("clients", folder.Name);
        Assert.Equal([0, 1, 1], vm.Rows.Select(r => r.Depth));

        vm.ToggleFolder(folder);
        Assert.Equal("archive/new/clients", Assert.Single(vm.Rows).Path);
    }

    [Fact]
    public async Task A_chain_ends_at_a_folder_with_a_change_of_its_own()
    {
        AddRun(5,
            Item("a/b", SyncRunAction.Created, folder: true),
            Item("a/b/c/x.txt", SyncRunAction.Changed));
        var vm = await LoadedAsync();

        Assert.Equal(["a/b", "a/b/c", "a/b/c/x.txt"], vm.Rows.Select(r => r.Path));
        Assert.Equal("a / ", vm.Rows[0].Prefix);
        Assert.NotNull(vm.Rows[0].Item);
    }

    [Theory]
    [InlineData(SyncRunAction.Created)]
    [InlineData(SyncRunAction.Moved)]
    public async Task A_folder_action_starts_collapsed_and_expands_level_by_level(SyncRunAction action)
    {
        AddRun(5,
            Item("a", action, folder: true),
            Item("a/b", action, folder: true),
            Item("a/b/c.txt", action),
            Item("a/d.txt", action));

        var vm = await LoadedAsync();

        var row = Assert.Single(vm.Rows);
        Assert.Equal("a", row.Path);
        Assert.Equal(3, row.Inside);

        vm.ToggleFolder(row);
        Assert.Equal(["a", "a/b", "a/d.txt"], vm.Rows.Select(r => r.Path));

        vm.ToggleFolder(vm.Rows[1]);
        Assert.Equal(["a", "a/b", "a/b/c.txt", "a/d.txt"], vm.Rows.Select(r => r.Path));
    }

    [Fact]
    public async Task A_folder_action_with_other_changes_inside_starts_open()
    {
        AddRun(5,
            Item("new", SyncRunAction.Created, folder: true),
            Item("new/1.txt", SyncRunAction.Created),
            Failure("new/2.txt"));

        var vm = await LoadedAsync();

        Assert.Equal(["new", "new/1.txt", "new/2.txt"], vm.Rows.Select(r => r.Path));
    }

    [Fact]
    public async Task A_path_search_shows_the_matches_inside_collapsed_folders()
    {
        AddRun(5,
            Item("new", SyncRunAction.Created, folder: true),
            Item("new/1.txt", SyncRunAction.Created),
            Item("docs/1.txt", SyncRunAction.Changed));
        var vm = await LoadedAsync();
        vm.ToggleFolder(vm.Rows.Single(r => r.Path == "docs"));

        vm.SetPathFilter("1.txt");

        Assert.Equal(["docs", "docs/1.txt", "new", "new/1.txt"], vm.Rows.Select(r => r.Path));
    }

    [Fact]
    public async Task A_deleted_folder_counts_its_former_content()
    {
        AddRun(5, Item("old", SyncRunAction.Deleted, folder: true, childCount: 5));

        var vm = await LoadedAsync();

        var row = Assert.Single(vm.Rows);
        Assert.Equal(new SyncChangeCounts(0, 0, 0, 6), row.Counts);
        Assert.Equal(5, row.Inside);
        Assert.Equal(new SyncChangeCounts(0, 0, 0, 6), vm.Totals);
    }

    [Fact]
    public async Task A_moved_folder_is_not_counted_twice_with_its_moved_children()
    {
        var folder = new SyncRunItem { Path = "bilder", OldPath = "fotos", Action = SyncRunAction.Moved, IsDirectory = true, ChildCount = 2, Direction = SyncRunDirection.ToLocal };
        var child = new SyncRunItem { Path = "bilder/1.jpg", OldPath = "fotos/1.jpg", Action = SyncRunAction.Moved, Direction = SyncRunDirection.ToLocal };
        AddRun(5, folder, child,
            new SyncRunItem { Path = "bilder/2.jpg", OldPath = "fotos/2.jpg", Action = SyncRunAction.Moved, Direction = SyncRunDirection.ToLocal });

        var vm = await LoadedAsync();

        var row = Assert.Single(vm.Rows);
        Assert.Equal(2, row.Inside);
        Assert.Equal(new SyncChangeCounts(0, 0, 3, 0), row.Counts);
        Assert.Equal(new SyncChangeCounts(0, 0, 3, 0), vm.Totals);
        Assert.False(vm.IsInMovedFolder(folder));
        Assert.True(vm.IsInMovedFolder(child));
    }

    [Fact]
    public async Task Filters_by_direction_and_path()
    {
        AddRun(5,
            Item("docs/a.txt", SyncRunAction.Created, SyncRunDirection.ToRemote),
            Item("docs/b.txt", SyncRunAction.Changed, SyncRunDirection.ToLocal),
            Item("pics/c.jpg", SyncRunAction.Deleted, SyncRunDirection.ToLocal));
        var vm = await LoadedAsync();

        vm.SetDirection(SyncRunDirection.ToLocal);
        Assert.Equal(["docs", "docs/b.txt", "pics", "pics/c.jpg"], vm.Rows.Select(r => r.Path));
        vm.SetDirection(null);

        vm.SetPathFilter("PICS");
        Assert.Equal(["pics", "pics/c.jpg"], vm.Rows.Select(r => r.Path));
    }

    [Fact]
    public async Task Failures_are_rows_of_the_tree_with_a_filter_of_their_own()
    {
        AddRun(5, Item("docs/ok.txt", SyncRunAction.Created), Failure("docs/a.txt"), Failure("docs/b.txt"));
        var vm = await LoadedAsync();

        Assert.Equal(["docs", "docs/a.txt", "docs/b.txt", "docs/ok.txt"], vm.Rows.Select(r => r.Path));
        Assert.Equal(new SyncChangeCounts(1, 0, 0, 0, Failed: 2), vm.Rows[0].Counts);
        Assert.Equal(2, vm.Totals.CountOf(SyncRunAction.Failed));

        vm.ToggleAction(SyncRunAction.Failed);

        Assert.Equal(["docs", "docs/a.txt", "docs/b.txt"], vm.Rows.Select(r => r.Path));
    }

    [Fact]
    public async Task Change_types_narrow_the_list_only_once_one_is_picked()
    {
        AddRun(5,
            Item("a.txt", SyncRunAction.Created),
            Item("b.txt", SyncRunAction.Changed),
            Item("c.txt", SyncRunAction.Deleted));
        var vm = await LoadedAsync();

        Assert.Equal(["a.txt", "b.txt", "c.txt"], vm.Rows.Select(r => r.Path));
        Assert.All(SyncHistoryViewModel.ActionOrder, action => Assert.False(vm.IsActionPicked(action)));

        vm.ToggleAction(SyncRunAction.Created);
        Assert.True(vm.IsActionPicked(SyncRunAction.Created));
        Assert.Equal(["a.txt"], vm.Rows.Select(r => r.Path));

        vm.ToggleAction(SyncRunAction.Deleted);
        Assert.Equal(["a.txt", "c.txt"], vm.Rows.Select(r => r.Path));

        vm.ToggleAction(SyncRunAction.Created);
        vm.ToggleAction(SyncRunAction.Deleted);
        Assert.Equal(["a.txt", "b.txt", "c.txt"], vm.Rows.Select(r => r.Path));
    }

    [Fact]
    public async Task Folders_sum_the_sizes_of_the_changed_files_below()
    {
        var failed = Failure("a/locked.txt");
        failed.SizeAfter = 1_000_000;   // nothing was transferred
        AddRun(5,
            Sized("a/b/new.txt", SyncRunAction.Created, null, 10),
            Sized("a/b/grown.txt", SyncRunAction.Changed, 5, 200),
            Sized("a/gone.txt", SyncRunAction.Deleted, 3000, null),
            failed,
            Item("old", SyncRunAction.Deleted, folder: true, childCount: 4));
        var vm = await LoadedAsync();

        Assert.Equal(3210, vm.Rows.Single(r => r.Path == "a").Size);
        Assert.Equal(210, vm.Rows.Single(r => r.Path == "a/b").Size);
        Assert.Equal(200, vm.Rows.Single(r => r.Path == "a/b/grown.txt").Size);
        Assert.Null(vm.Rows.Single(r => r.Path == "old").Size);   // recorded without its children

        vm.ToggleAction(SyncRunAction.Created);

        Assert.Equal(10, vm.Rows[0].Size);   // the sum follows the filter like the counts do
    }

    [Fact]
    public async Task A_failure_does_not_replace_another_entry_of_the_same_path()
    {
        AddRun(5,
            Item("docs", SyncRunAction.Created, folder: true),
            Item("docs/a.txt", SyncRunAction.Created),
            Failure("docs", SyncFailureOperation.List));
        var vm = await LoadedAsync();

        Assert.Equal(["docs", "docs"], vm.Rows.Where(r => r.Path == "docs").Select(r => r.Path));
        Assert.Single(vm.Rows, r => r.Path == "docs/a.txt" || r.IsCollapsed);
        Assert.Single(vm.Rows, r => r.Item?.Action == SyncRunAction.Failed);

        await vm.SelectRowAsync(vm.Rows.Single(r => r.Item?.Action == SyncRunAction.Failed));
        Assert.Single(vm.Rows, vm.IsSelected);
    }

    /// <summary>A failure of the whole run is recorded without a path (sync root of the share).</summary>
    [Fact]
    public async Task A_failure_without_a_path_is_a_top_level_row()
    {
        AddRun(5, Failure("", operation: null, reason: "connection lost"), Item("a.txt", SyncRunAction.Created));

        var vm = await LoadedAsync();

        Assert.Equal(["", "a.txt"], vm.Rows.Select(r => r.Path));
        Assert.Equal([0, 0], vm.Rows.Select(r => r.Depth));
    }

    [Fact]
    public async Task Capped_details_keep_the_exact_counters_of_the_run()
    {
        var run = AddRun(5, Item("a.txt", SyncRunAction.Created));
        run.ItemsTruncated = true;
        run.CreatedToLocal = 30_000;
        run.ChangedToRemote = 7;
        run.DeletedLocal = 2;
        run.FailureCount = 4;

        var vm = await LoadedAsync();

        Assert.Equal(new SyncChangeCounts(30_000, 7, 0, 2, Failed: 4), vm.Totals);
    }

    [Fact]
    public void ChangeCounts_read_each_action()
    {
        var counts = new SyncChangeCounts(Created: 1, Changed: 2, Moved: 3, Deleted: 4, Failed: 5);

        Assert.Equal(15, counts.Total);
        Assert.Equal(1, counts.CountOf(SyncRunAction.Created));
        Assert.Equal(2, counts.CountOf(SyncRunAction.Changed));
        Assert.Equal(3, counts.CountOf(SyncRunAction.Moved));
        Assert.Equal(4, counts.CountOf(SyncRunAction.Deleted));
        Assert.Equal(5, counts.CountOf(SyncRunAction.Failed));
        Assert.True(default(SyncChangeCounts).IsEmpty);
    }
}
