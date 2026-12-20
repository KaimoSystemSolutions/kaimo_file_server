using Xunit;
using FileBrowserPage = Kaimo_File_Server.Web.Components.Pages.Files.FileBrowser.FileBrowser;

namespace Kaimo_File_Server.Web.Tests.Pages;

/// <summary>
/// Explorer-style keyboard navigation of the file list: where the cursor lands for the
/// navigation keys, and which entry type-ahead (typing the start of a name) jumps to.
/// </summary>
public sealed class FileBrowserKeyboardTests
{
    [Theory]
    [InlineData("ArrowDown", 2, 3)]
    [InlineData("ArrowDown", 9, 9)]
    [InlineData("ArrowDown", -1, 0)]
    [InlineData("ArrowUp", 4, 3)]
    [InlineData("ArrowUp", 0, 0)]
    [InlineData("ArrowUp", -1, 0)]
    [InlineData("Home", 7, 0)]
    [InlineData("End", 2, 9)]
    [InlineData("End", -1, 9)]
    [InlineData("PageDown", 2, 7)]
    [InlineData("PageDown", 8, 9)]
    [InlineData("PageDown", -1, 4)]
    [InlineData("PageUp", 7, 2)]
    [InlineData("PageUp", 3, 0)]
    [InlineData("Tab", 3, 3)]
    public void NavigationIndex_MovesTheCursorLikeExplorer(string key, int current, int expected)
        => Assert.Equal(expected, FileBrowserPage.NavigationIndex(key, current, count: 10, pageRows: 5));

    [Fact]
    public void NavigationIndex_PagesAtLeastOneRow_WhenTheViewportIsTiny()
        => Assert.Equal(3, FileBrowserPage.NavigationIndex("PageDown", 2, count: 10, pageRows: 0));

    private static readonly string[] Names = ["Alpha", "beta", "Bravo", "charlie", "Beta2"];

    [Theory]
    [InlineData("b", -1, 1)]   // nothing selected: first match from the top
    [InlineData("b", 1, 2)]    // a new letter starts after the cursor, so repeating it cycles
    [InlineData("b", 4, 1)]    // ... and wraps around at the end
    [InlineData("br", 1, 2)]
    [InlineData("be", 1, 1)]   // a longer prefix keeps a cursor that still matches
    [InlineData("bb", 1, 2)]   // one letter typed repeatedly cycles like the single letter
    [InlineData("BRA", -1, 2)] // case-insensitive
    [InlineData("a", 0, 0)]    // the only match wraps back to itself
    [InlineData("x", 0, -1)]
    [InlineData("", 0, -1)]
    public void TypeAheadIndex_FindsTheEntryStartingWithThePrefix(string prefix, int current, int expected)
        => Assert.Equal(expected, FileBrowserPage.TypeAheadIndex(Names, current, prefix));

    [Fact]
    public void TypeAheadIndex_EmptyFolder_FindsNothing()
        => Assert.Equal(-1, FileBrowserPage.TypeAheadIndex([], -1, "a"));
}
