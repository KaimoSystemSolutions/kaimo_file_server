using Kaimo_File_Server.Infrastructure.Backup.Restic;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Components.ViewModels.Backup;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Backup;

/// <summary>
/// Tree of the "Changes" view of the restore tab: folders sum the changes below them and fold,
/// chains of single folders share one row, the filters are additive and a search opens every
/// folder with a match. Same rules as the delta tree of the sync history.
/// </summary>
public sealed class BackupChangeTreeTests
{
    private static BackupChange Added(string path, bool dir = false) => new(path, BackupChangeKind.Added, dir);
    private static BackupChange Modified(string path, bool dir = false) => new(path, BackupChangeKind.Modified, dir);
    private static BackupChange Removed(string path, bool dir = false) => new(path, BackupChangeKind.Removed, dir);

    private static BackupChangeRow[] Build(IEnumerable<BackupChange> items, string text = "",
        IReadOnlyDictionary<string, bool>? collapsed = null, BackupChangeColumn? sort = null, bool descending = false,
        Func<string, string>? displayPath = null, params BackupChangeKind[] kinds)
        => BackupChangeTree.Build(items,
            new BackupChangeTreeQuery(kinds.ToHashSet(), text, collapsed ?? new Dictionary<string, bool>(), sort, descending),
            displayPath);

    private static string[] Names(IEnumerable<BackupChangeRow> rows) => rows.Select(r => new string(' ', r.Depth) + r.Name).ToArray();

    [Fact]
    public void Folders_SumTheChangesBelowThem()
    {
        var rows = Build([Added("a/b/x.txt"), Removed("a/b/y.txt"), Modified("a/z.txt")]);

        Assert.Equal(["a", " b", "  x.txt", "  y.txt", " z.txt"], Names(rows));
        Assert.Equal(new SyncChangeCounts(1, 1, 0, 1), rows[0].Counts);
        Assert.Equal(new SyncChangeCounts(1, 0, 0, 1), rows[1].Counts);
        Assert.True(rows[0].IsFolder);
        Assert.Null(rows[0].Change);
        Assert.Equal(BackupChangeKind.Added, rows[2].Change?.Kind);
        Assert.False(rows[2].IsFolder);
        Assert.Equal(new SyncChangeCounts(1, 0, 0, 0), rows[2].Counts);
    }

    [Fact]
    public void AChainOfSingleFolders_SharesOneRow_WithThePathAsPrefix()
    {
        var rows = Build([Added("Buchhaltung/2026/Dezember/r1.pdf"), Added("Buchhaltung/2026/Dezember/r2.pdf")]);

        Assert.Equal(["Dezember", " r1.pdf", " r2.pdf"], Names(rows));
        Assert.Equal("Buchhaltung / 2026 / ", rows[0].Prefix);
        Assert.Equal("Buchhaltung/2026/Dezember", rows[0].Path);
    }

    [Fact]
    public void AFolderWithAChangeOfItsOwn_IsNeverMergedIntoTheChain()
    {
        var rows = Build([Added("new", dir: true), Added("new/sub", dir: true), Added("new/sub/a.txt")],
            collapsed: new Dictionary<string, bool> { ["new"] = false, ["new/sub"] = false });

        Assert.Equal(["new", " sub", "  a.txt"], Names(rows));
        Assert.Equal("", rows[0].Prefix);
    }

    [Fact]
    public void AFolderRemovedAsAWhole_StartsCollapsed_AndCountsItsContent()
    {
        var rows = Build([Removed("old", dir: true), Removed("old/a.txt"), Removed("old/b.txt"), Modified("keep.txt")]);

        Assert.Equal(["old", "keep.txt"], Names(rows));
        var old = rows[0];
        Assert.True(old.IsCollapsed);
        Assert.True(old.HasChildren);
        Assert.Equal(2, old.Inside);
        Assert.Equal(BackupChangeKind.Removed, old.Change?.Kind);
        Assert.Equal(new SyncChangeCounts(0, 0, 0, 3), old.Counts);
    }

    [Fact]
    public void AFolderWithOtherChangesInside_StartsOpen()
    {
        var rows = Build([Added("docs", dir: true), Added("docs/a.txt"), Modified("docs/b.txt")]);

        Assert.False(rows[0].IsCollapsed);
        Assert.Equal(["docs", " a.txt", " b.txt"], Names(rows));
    }

    [Fact]
    public void TheUsersChoice_FoldsAndOpensFolders()
    {
        var items = new[] { Removed("old", dir: true), Removed("old/a.txt"), Added("a/x.txt"), Added("a/y.txt") };

        var rows = Build(items, collapsed: new Dictionary<string, bool> { ["a"] = true, ["old"] = false });

        Assert.Equal(["a", "old", " a.txt"], Names(rows));
        Assert.True(rows[0].IsCollapsed);
        Assert.Equal(2, rows[0].Inside);
    }

    [Fact]
    public void TheKindFilter_IsAdditive_AndNoneShowsAll()
    {
        var items = new[] { Added("a.txt"), Modified("b.txt"), Removed("c.txt") };

        Assert.Equal(["a.txt", "b.txt", "c.txt"], Names(Build(items)));
        Assert.Equal(["a.txt"], Names(Build(items, kinds: [BackupChangeKind.Added])));
        Assert.Equal(["a.txt", "c.txt"], Names(Build(items, kinds: [BackupChangeKind.Added, BackupChangeKind.Removed])));
    }

    [Fact]
    public void FilteredFolders_CountOnlyTheShownChanges()
    {
        var rows = Build([Added("d/a.txt"), Removed("d/b.txt")], kinds: [BackupChangeKind.Removed]);

        Assert.Equal(["d", " b.txt"], Names(rows));
        Assert.Equal(new SyncChangeCounts(0, 0, 0, 1), rows[0].Counts);
    }

    [Fact]
    public void ASearch_OpensEveryFolderWithAMatch_AndIgnoresCase()
    {
        // "old" starts folded without a search (removed as a whole).
        var items = new[] { Removed("old", dir: true), Removed("old/Report.pdf"), Removed("old/other.txt"), Added("new.txt") };

        var rows = Build(items, text: "report");

        Assert.Equal(["old", " Report.pdf"], Names(rows));
        Assert.False(rows[0].IsCollapsed);
    }

    [Fact]
    public void DuringASearch_TheUserCanStillFoldAFolder()
    {
        var rows = Build([Added("a/x.txt")], text: "x", collapsed: new Dictionary<string, bool> { ["a"] = true });

        Assert.Equal(["a"], Names(rows));
        Assert.True(rows[0].IsCollapsed);
    }

    [Fact]
    public void HomeFolders_ShowTheirOwnersName_AndAreFoundByIt()
    {
        const string home = "6f9619ff8b86d011b42d00c04fc964ff";
        string Display(string path) => path.StartsWith(home, StringComparison.Ordinal) ? "alice" + path[home.Length..] : path;
        var items = new[] { Added(home + "/notes.txt"), Added(home + "/todo.txt"), Added("other.txt") };

        var rows = Build(items, displayPath: Display);
        Assert.Equal(["alice", " notes.txt", " todo.txt", "other.txt"], Names(rows));
        Assert.Equal(home, rows[0].Path);

        Assert.Equal(["alice", " notes.txt"], Names(Build(items, text: "alice/notes", displayPath: Display)));
    }

    [Fact]
    public void Rows_AreSortedByName_PerLevel_AndCanBeSortedByChange()
    {
        var items = new[] { Removed("b.txt"), Added("c.txt"), Modified("a.txt") };

        Assert.Equal(["a.txt", "b.txt", "c.txt"], Names(Build(items)));
        Assert.Equal(["c.txt", "b.txt", "a.txt"], Names(Build(items, sort: BackupChangeColumn.Name, descending: true)));
        Assert.Equal(["c.txt", "a.txt", "b.txt"], Names(Build(items, sort: BackupChangeColumn.Change)));
        Assert.Equal(["b.txt", "a.txt", "c.txt"], Names(Build(items, sort: BackupChangeColumn.Change, descending: true)));
    }

    [Fact]
    public void Folders_ComeBeforeFiles_ByDefault()
    {
        var items = new[] { Added("a.txt"), Added("z/x.txt"), Removed("m", dir: true), Modified("b.txt") };

        Assert.Equal(["m", "z", " x.txt", "a.txt", "b.txt"], Names(Build(items)));
        Assert.Equal(["m", "z", " x.txt", "a.txt", "b.txt"], Names(Build(items, sort: BackupChangeColumn.Name)));
    }

    [Fact]
    public void ADescendingSort_PutsTheFoldersLast_StillGrouped()
    {
        var items = new[] { Added("a.txt"), Added("z/x.txt"), Removed("m", dir: true), Modified("b.txt") };

        Assert.Equal(["b.txt", "a.txt", "z", " x.txt", "m"], Names(Build(items, sort: BackupChangeColumn.Name, descending: true)));
    }

    [Fact]
    public void SortingByChange_KeepsTheFoldersGrouped()
    {
        var items = new[] { Removed("a.txt"), Added("b.txt"), Removed("old", dir: true), Added("new", dir: true) };

        Assert.Equal(["new", "old", "b.txt", "a.txt"], Names(Build(items, sort: BackupChangeColumn.Change)));
        Assert.Equal(["a.txt", "b.txt", "old", "new"], Names(Build(items, sort: BackupChangeColumn.Change, descending: true)));
    }

    [Fact]
    public void TheSortCycle_IsTheFileBrowsersOne()
    {
        Assert.Equal((BackupChangeColumn.Change, true), BackupChangeTree.NextSort(null, false, BackupChangeColumn.Change));
        Assert.Equal((BackupChangeColumn.Change, false), BackupChangeTree.NextSort(BackupChangeColumn.Change, true, BackupChangeColumn.Change));
        Assert.Equal(((BackupChangeColumn?)null, false), BackupChangeTree.NextSort(BackupChangeColumn.Change, false, BackupChangeColumn.Change));
        Assert.Equal((BackupChangeColumn.Name, true), BackupChangeTree.NextSort(BackupChangeColumn.Change, false, BackupChangeColumn.Name));
    }

    [Fact]
    public void NoChanges_GiveNoRows()
        => Assert.Empty(Build([]));

    [Fact]
    public void TheKindsMapOntoTheSyncChips()
    {
        Assert.Equal(Kaimo_File_Server.Core.Domain.SyncRunAction.Created, BackupChangeTree.ToAction(BackupChangeKind.Added));
        Assert.Equal(Kaimo_File_Server.Core.Domain.SyncRunAction.Changed, BackupChangeTree.ToAction(BackupChangeKind.Modified));
        Assert.Equal(Kaimo_File_Server.Core.Domain.SyncRunAction.Deleted, BackupChangeTree.ToAction(BackupChangeKind.Removed));
    }
}
