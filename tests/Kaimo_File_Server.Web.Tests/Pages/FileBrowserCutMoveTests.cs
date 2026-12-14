using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Web.Components.ViewModels;
using Xunit;
using FileBrowserPage = Kaimo_File_Server.Web.Components.Pages.Files.FileBrowser.FileBrowser;

namespace Kaimo_File_Server.Web.Tests.Pages;

/// <summary>
/// The first phase of a cut within one share: items move in place (like drag and drop), so they
/// keep their times, versions and permissions. Only an item whose name already exists in the
/// target folder is left for the copy + delete phase, which merges folders and overwrites files.
/// </summary>
public sealed class FileBrowserCutMoveTests
{
    private static FileMetadata Item(string path)
        => new() { Path = path, Name = path[(path.LastIndexOf('/') + 1)..], Acl = [] };

    private static readonly List<FileMetadata> Items = [Item("src"), Item("a.txt"), Item("b.txt")];

    private readonly List<string> _moved = [];

    private Task<OperationResult> Move(FileMetadata item)
    {
        _moved.Add(item.Path);
        return Task.FromResult(OperationResult.Ok());
    }

    [Fact]
    public async Task FreeNames_AreMoved_FoldersAsAWhole()
    {
        var (failed, existing) = await FileBrowserPage.MoveCutItemsAsync(Items, [Item("target/other.txt")], Move, _ => { });

        Assert.Equal(["src", "a.txt", "b.txt"], _moved);
        Assert.Empty(failed);
        Assert.Empty(existing);
    }

    [Fact]
    public async Task NamesTakenInTheTarget_AreNotMoved_ButReturnedForMerging()
    {
        var (failed, existing) = await FileBrowserPage.MoveCutItemsAsync(
            Items, [Item("target/SRC"), Item("target/b.txt")], Move, _ => { });

        Assert.Equal(["a.txt"], _moved);
        Assert.Empty(failed);
        Assert.Equal(["src", "b.txt"], existing.Select(i => i.Path));
    }

    [Fact]
    public async Task FailedMove_IsReported_AndTheRestStillMoves()
    {
        var (failed, existing) = await FileBrowserPage.MoveCutItemsAsync(Items, [],
            item => item.Name == "a.txt" ? Task.FromResult(OperationResult.Fail("denied")) : Move(item), _ => { });

        Assert.Equal(["a.txt"], failed);
        Assert.Equal(["src", "b.txt"], _moved);
        Assert.Empty(existing);
    }

    [Fact]
    public async Task StopRequested_PropagatesBeforeTheNextMove()
    {
        await Assert.ThrowsAsync<OperationCanceledException>(() => FileBrowserPage.MoveCutItemsAsync(
            Items, [], Move, _ => { if (_moved.Count == 1) throw new OperationCanceledException(); }));

        Assert.Equal(["src"], _moved);
    }
}
