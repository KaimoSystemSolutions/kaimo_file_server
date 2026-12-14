using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Services.CloudSync;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Services.Sync;

/// <summary>
/// Moves arrive as delete + create (no provider item ids yet). After the run they are paired
/// by size and time, else by size and file name; only a unique match becomes a guessed move.
/// </summary>
public sealed class SyncMovePairingTests
{
    private static readonly DateTime T = new(2026, 12, 7, 2, 0, 0, DateTimeKind.Utc);
    private long _nextId;

    private SyncRunItem Deleted(string path, long size = 10, DateTime? modified = null,
        SyncRunDirection direction = SyncRunDirection.ToRemote, bool isDirectory = false) => new()
    {
        Id = ++_nextId, Path = path, Action = SyncRunAction.Deleted, Direction = direction, IsDirectory = isDirectory,
        SizeBefore = isDirectory ? null : size, ModifiedBeforeUtc = modified ?? T
    };

    private SyncRunItem Created(string path, long size = 10, DateTime? modified = null,
        SyncRunDirection direction = SyncRunDirection.ToRemote, bool isDirectory = false) => new()
    {
        Id = ++_nextId, Path = path, Action = SyncRunAction.Created, Direction = direction, IsDirectory = isDirectory,
        SizeAfter = isDirectory ? null : size, ModifiedAfterUtc = modified ?? T
    };

    [Fact]
    public void UniqueMatch_BecomesAGuessedMove()
    {
        var deleted = Deleted("a/x.txt");
        var created = Created("b/renamed.txt", modified: T.AddMilliseconds(400));

        var result = SyncMovePairing.Pair([deleted, created], previousPaths: null);

        Assert.Equal([deleted.Id, created.Id], result.Remove.Select(r => r.Id).Order());
        var moved = Assert.Single(result.Add);
        Assert.Equal((SyncRunAction.Moved, "b/renamed.txt", "a/x.txt"), (moved.Action, moved.Path, moved.OldPath));
        Assert.Equal((SyncMoveConfidence.Guessed, SyncRunDirection.ToRemote), (moved.MoveConfidence!.Value, moved.Direction!.Value));
        Assert.Equal((10L, 10L), (moved.SizeBefore!.Value, moved.SizeAfter!.Value));
    }

    [Theory]
    [InlineData(11, 0, SyncRunDirection.ToRemote)]   // other size
    [InlineData(10, 2, SyncRunDirection.ToRemote)]   // other second and other name
    [InlineData(10, 0, SyncRunDirection.ToLocal)]    // other endpoint
    public void DifferentSizeTimeOrDirection_IsNoMove(long size, int seconds, SyncRunDirection direction)
    {
        var result = SyncMovePairing.Pair(
            [Deleted("a/x.txt"), Created("b/y.txt", size, T.AddSeconds(seconds), direction)], previousPaths: null);

        Assert.Empty(result.Remove);
        Assert.Empty(result.Add);
    }

    [Fact]
    public void AmbiguousMatch_StaysDeleteAndCreate()
    {
        var result = SyncMovePairing.Pair(
            [Deleted("a/x.txt"), Created("b/one.txt"), Created("b/two.txt")], previousPaths: null);

        Assert.Empty(result.Add);
    }

    [Fact]
    public void SameFileName_BreaksATie()
    {
        var result = SyncMovePairing.Pair(
            [Deleted("a/x.txt"), Created("b/x.txt"), Created("b/y.txt")], previousPaths: null);

        Assert.Equal("b/x.txt", Assert.Single(result.Add).Path);
    }

    [Fact]
    public void SameExtension_BreaksATie()
    {
        var result = SyncMovePairing.Pair(
            [Deleted("a/x.docx"), Created("b/y.docx"), Created("b/z.pdf")], previousPaths: null);

        Assert.Equal("b/y.docx", Assert.Single(result.Add).Path);
    }

    // Cut and paste (and some servers) write the moved file anew, so it gets a new modification time.

    [Fact]
    public void SameNameAndSize_WithANewModificationTime_IsAMove()
    {
        var result = SyncMovePairing.Pair(
            [Deleted("setup.exe", 392320), Created("tools/Setup.exe", 392320, T.AddDays(90))], previousPaths: null);

        var moved = Assert.Single(result.Add);
        Assert.Equal((SyncRunAction.Moved, "tools/Setup.exe", "setup.exe"), (moved.Action, moved.Path, moved.OldPath));
        Assert.Equal((T, T.AddDays(90)), (moved.ModifiedBeforeUtc!.Value, moved.ModifiedAfterUtc!.Value));
        Assert.Equal(2, result.Remove.Count);
    }

    [Fact]
    public void SameNameAndSize_TwiceAtTheNewTime_StaysDeleteAndCreate()
    {
        var result = SyncMovePairing.Pair(
            [Deleted("a/x.txt"), Created("b/x.txt", modified: T.AddDays(1)), Created("c/x.txt", modified: T.AddDays(2))],
            previousPaths: null);

        Assert.Empty(result.Remove);
        Assert.Empty(result.Add);
    }

    [Fact]
    public void MatchingTime_WinsOverAMatchingName()
    {
        var result = SyncMovePairing.Pair(
            [Deleted("a/x.txt"), Created("b/renamed.txt"), Created("c/x.txt", modified: T.AddDays(1))], previousPaths: null);

        Assert.Equal("b/renamed.txt", Assert.Single(result.Add).Path);
    }

    [Fact]
    public void FolderWithTheSameContent_CollapsesToOneFolderMove_ChildrenKeptForDrillDown()
    {
        var oldFolder = Deleted("old", isDirectory: true);
        var newFolder = Created("new", isDirectory: true);
        var children = new[] { Created("new/a.txt", 3), Created("new/sub", isDirectory: true), Created("new/sub/b.txt", 4) };
        string[] previous = ["old", "old/a.txt", "old/sub", "old/sub/b.txt", "kept.txt"];

        var result = SyncMovePairing.Pair([oldFolder, newFolder, .. children], previous);

        Assert.Equal(5, result.Remove.Count);
        var folder = Assert.Single(result.Add, r => r.Path == "new");
        Assert.Equal(("old", 3, true), (folder.OldPath, folder.ChildCount, folder.IsDirectory));
        Assert.Equal(SyncRunAction.Moved, folder.Action);
        Assert.Equal("old/sub/b.txt", Assert.Single(result.Add, r => r.Path == "new/sub/b.txt").OldPath);
        Assert.All(result.Add, r => Assert.Equal(SyncMoveConfidence.Guessed, r.MoveConfidence));
    }

    [Fact]
    public void FolderWithDifferentContent_IsNoMove_ButTheDeletedFolderGetsItsChildCount()
    {
        var oldFolder = Deleted("old", isDirectory: true);
        var result = SyncMovePairing.Pair(
            [oldFolder, Created("new", isDirectory: true), Created("new/other.txt")],
            ["old", "old/a.txt", "old/b.txt"]);

        Assert.Equal(oldFolder.Id, Assert.Single(result.Remove).Id);
        var updated = Assert.Single(result.Add);
        Assert.Equal((SyncRunAction.Deleted, "old", 2), (updated.Action, updated.Path, updated.ChildCount!.Value));
    }

    [Fact]
    public void WithoutDeletes_NothingPairs()
    {
        var result = SyncMovePairing.Pair([Created("a.txt"), Created("b.txt")], previousPaths: null);

        Assert.Empty(result.Remove);
        Assert.Empty(result.Add);
    }
}
