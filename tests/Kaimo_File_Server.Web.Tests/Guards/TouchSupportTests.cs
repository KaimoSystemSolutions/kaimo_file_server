using System.Text.RegularExpressions;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Guards;

/// <summary>
/// iOS never raises "contextmenu" for a held finger, ignores the unprefixed "user-select" and zooms on a
/// double tap. Without the workarounds checked here the file list has no menu and opens nothing there.
/// </summary>
public class TouchSupportTests
{
    [Fact]
    public void PageLoadsTheLongPressScript()
    {
        Assert.Contains("new MouseEvent('contextmenu'", Read("Scripts", "ui", "longPress.ts"));
        Assert.Contains(@"<script src=""js/ui/longPress.js""></script>", Read("Components", "App.razor"));
    }

    /// <summary>
    /// On a touch laptop a menu opened by touch may be closed with the mouse. The browser's own menu event is
    /// swallowed only for that touch; otherwise every later right-click would do nothing.
    /// </summary>
    [Fact]
    public void AnyLaterInput_EndsTheTouch_SoRightClicksWorkAgain()
        => Assert.Matches(@"\['pointerdown', 'keydown'\][^;]*opened = false", Read("Scripts", "ui", "longPress.ts"));

    [Theory]
    [InlineData("Components", "Pages", "Files", "FileBrowser", "FileBrowser.razor.css")]
    [InlineData("Components", "Pages", "Search", "SearchResultsPage.razor.css")]
    public void RowsWithAMenu_AreNotSelectedAsTextOnIos(params string[] file)
    {
        var css = Read(file);
        Assert.Equal(Regex.Count(css, @"(?<!-)user-select: none;"), Regex.Count(css, "-webkit-user-select: none;"));
    }

    [Fact]
    public void DoubleTapOnAFileRow_OpensInsteadOfZooming()
        => Assert.Matches(@"\.file-grid-row \{[^}]*touch-action: manipulation;",
            Read("Components", "Pages", "Files", "FileBrowser", "FileBrowser.razor.css"));

    private static string Read(params string[] relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var root = Path.Combine(dir.FullName, "src", "Kaimo_File_Server.Web");
            if (Directory.Exists(root)) return File.ReadAllText(Path.Combine([root, .. relative]));
        }
        throw new DirectoryNotFoundException("src/Kaimo_File_Server.Web not found above the test output.");
    }
}
