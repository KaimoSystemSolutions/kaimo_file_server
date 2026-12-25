using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.JSInterop;
using Xunit;
using FileBrowserPage = Kaimo_File_Server.Web.Components.Pages.Files.FileBrowser.FileBrowser;

namespace Kaimo_File_Server.Web.Tests.Guards;

/// <summary>
/// Explorer-style keyboard behavior of the file browser that lives in markup and the page-level
/// key script (fileKeyboard.ts), where no bUnit render of the full page exists: Ctrl+Shift+N opens the
/// create-folder dialog, and the dialog puts the caret into its name field right away.
/// </summary>
public class FileBrowserShortcutTests
{
    private const string ShortcutMethod = "OpenCreateFolderFromShortcut";

    [Fact]
    public void CtrlShiftN_IsHandledPageLevel_AndInvokesTheCreateFolderShortcut()
    {
        var script = Read("Scripts", "files", "fileKeyboard.ts");

        var handler = Regex.Match(script,
            @"document\.addEventListener\('keydown'[^;]*?event\.shiftKey[^;]*?'n'.*?invoke\('(?<method>\w+)'\)",
            RegexOptions.Singleline);

        Assert.True(handler.Success, "No page-level Ctrl+Shift+N keydown handler found in fileKeyboard.ts");
        Assert.Equal(ShortcutMethod, handler.Groups["method"].Value);
    }

    [Fact]
    public void CreateFolderShortcut_IsJsInvokableOnTheFileBrowser()
    {
        var method = typeof(FileBrowserPage).GetMethod(ShortcutMethod, BindingFlags.Public | BindingFlags.Instance);

        Assert.NotNull(method);
        Assert.NotNull(method!.GetCustomAttribute<JSInvokableAttribute>());
        Assert.Equal(typeof(Task), method.ReturnType);
    }

    /// <summary>Each case names tokens that must all appear in one page-level keydown handler.</summary>
    [Theory]
    [InlineData("OnListNavigationKey", "'Home'", "'End'", "'PageUp'", "'PageDown'")]
    [InlineData("OnListNavigationKey", "event.altKey && event.key === 'ArrowUp'")]
    [InlineData("SelectByTypeAhead", "event.key.length === 1")]
    [InlineData("OpenPropertiesFromShortcut", "event.altKey", "'Enter'")]
    [InlineData("OpenContextMenuFromShortcut", "'ContextMenu'", "event.shiftKey && event.key === 'F10'")]
    [InlineData("RefreshFromShortcut", "'F5'")]
    public void ExplorerShortcut_IsHandledPageLevel(string method, params string[] tokens)
    {
        var handlers = Read("Scripts", "files", "fileKeyboard.ts").Split("document.addEventListener('keydown'");

        Assert.Contains(handlers, h =>
            Regex.IsMatch(h, @"invoke(<[^>]*>)?\('" + method + "'") && tokens.All(h.Contains));
    }

    [Fact]
    public void EveryMethodTheKeyScriptInvokes_IsJsInvokableOnTheFileBrowser()
    {
        var invoked = Regex.Matches(Read("Scripts", "files", "fileKeyboard.ts"), @"invoke(<[^>]*>)?\('(?<m>\w+)'")
            .Select(m => m.Groups["m"].Value).Distinct().ToList();

        Assert.Contains("SelectByTypeAhead", invoked);
        var missing = invoked.Where(name => typeof(FileBrowserPage)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .All(m => m.Name != name || m.GetCustomAttribute<JSInvokableAttribute>() is null));
        Assert.Empty(missing);
    }

    [Fact]
    public void CreateFolderDialog_FocusesTheNameField()
    {
        var markup = Read("Components", "Pages", "Files", "FileBrowser", "FileBrowser.razor");
        var code = Read("Components", "Pages", "Files", "FileBrowser", "FileBrowser.Lifecycle.cs");

        var input = Regex.Match(markup, @"<input[^>]*Web_CreateFolder_Placeholder[^>]*>", RegexOptions.Singleline);
        Assert.True(input.Success, "Create-folder name input not found");
        var reference = Regex.Match(input.Value, @"@ref=""(?<field>\w+)""");
        Assert.True(reference.Success, "Create-folder name input has no @ref to focus it");

        var show = Regex.Match(code, @"ShowCreateFolderDialog\(\)\s*\{(?<body>.*?)\n    \}", RegexOptions.Singleline);
        Assert.True(show.Success, "ShowCreateFolderDialog not found");
        Assert.Contains($"TryFocusAsync({reference.Groups["field"].Value}", show.Groups["body"].Value);
    }

    [Fact]
    public void TypeAhead_RevealsTheMatchSmoothly_ArrowKeysStayInstant()
    {
        var keys = Read("Scripts", "files", "fileKeyboard.ts");

        Assert.Matches(@"revealRow\(await invoke<[^>]+>\('SelectByTypeAhead', typeAhead\), true\)", keys);
        Assert.Matches(@"revealRow\(await invoke<[^>]+>\('OnListNavigationKey'[^;]*\)\);", keys);
        Assert.Contains("prefers-reduced-motion", Read("Scripts", "files", "fileMarquee.ts"));
    }

    [Fact]
    public void KeyHandlers_LiveInTheirOwnScript_WhichThePageLoads()
    {
        Assert.DoesNotContain("'keydown'", Read("Scripts", "files", "fileMarquee.ts"));
        Assert.Contains("window.fileKeyboard.attach(", Read("Scripts", "files", "fileMarquee.ts"));
        Assert.Contains(@"<script src=""js/files/fileKeyboard.js""></script>", Read("Components", "App.razor"));
    }

    [Fact]
    public void RevealedRows_StayClearOfTheStickySearchBar()
    {
        var script = Read("Scripts", "files", "fileMarquee.ts");

        // One helper does all row scrolling and reserves the search bar's height first.
        Assert.Single(Regex.Matches(script, @"\.scrollIntoView\("));
        Assert.Contains(".search-bar-container", script);
        Assert.Contains("scrollPaddingTop", script);
    }

    [Fact]
    public void OverlayCheck_CoversTheShareLinkAndUploadConflictDialogs()
    {
        var code = Read("Components", "Pages", "Files", "FileBrowser", "FileBrowser.Interactions.cs");

        var check = Regex.Match(code, @"bool IsOverlayOpen =>(?<body>.*?);", RegexOptions.Singleline);
        Assert.True(check.Success, "IsOverlayOpen not found");
        Assert.Contains("_shareLinkDialogComponent?.IsOpen == true", check.Groups["body"].Value);
        Assert.Contains("HasPendingConflicts", check.Groups["body"].Value);
    }

    [Fact]
    public void ListKeys_LeaveAnOpenDialogAlone_EvenWhenFocusIsOnThePage()
    {
        var keys = Read("Scripts", "files", "fileKeyboard.ts");

        // Not every dialog backdrop is focusable, so focus may sit on <body> while one is open.
        var owns = Regex.Match(keys, @"function ownsListKeys\(.*?\n        \}", RegexOptions.Singleline);
        Assert.True(owns.Success, "ownsListKeys not found");
        Assert.Contains("!document.querySelector('.modal-backdrop')", owns.Value);
    }

    [Fact]
    public void ScrollToIndex_SettlesOnTheCursorRow_NotTheFirstSelectedRow()
    {
        var script = Read("Scripts", "files", "fileMarquee.ts");

        var scroll = Regex.Match(script, @"function scrollToIndex\((?<params>[^)]*)\)(?<body>.*?)\n    \}", RegexOptions.Singleline);
        Assert.True(scroll.Success, "scrollToIndex not found");
        Assert.Contains("path", scroll.Groups["params"].Value);
        Assert.Contains("data-path", scroll.Groups["body"].Value);
        Assert.Contains("scrollToIndex(selector, result.index, result.itemHeight, result.hasParent, smooth, result.path)", script);
    }

    [Fact]
    public void RenameDialog_FocusesTheNameField()
    {
        var markup = Read("Components", "Pages", "Files", "FileBrowser", "FileBrowser.razor");
        var code = Read("Components", "Pages", "Files", "FileBrowser", "FileBrowser.Interactions.cs");

        var input = Regex.Match(markup, @"<input[^>]*Web_Rename_Placeholder[^>]*>", RegexOptions.Singleline);
        Assert.True(input.Success, "Rename input not found");
        var reference = Regex.Match(input.Value, @"@ref=""(?<field>\w+)""");
        Assert.True(reference.Success, "Rename input has no @ref to focus it");

        var show = Regex.Match(code, @"RenameSelected\(\)\s*\{(?<body>.*?)\n    \}", RegexOptions.Singleline);
        Assert.True(show.Success, "RenameSelected not found");
        Assert.Contains($"TryFocusAsync({reference.Groups["field"].Value}", show.Groups["body"].Value);
    }

    [Fact]
    public void FileDrop_IsAcceptedAnywhereOnThePage_ExceptWhileADialogIsOpen()
    {
        var script = Read("Scripts", "files", "fileUpload.ts");
        var init = script[script.IndexOf("function initFileUpload(", StringComparison.Ordinal)..];

        // The list only shows the highlight; the pointer does not have to be over it.
        Assert.DoesNotContain(".contains(e.target", init);
        Assert.Contains("document.querySelector('.modal-backdrop')", init);
    }

    [Fact]
    public void PublicUploadLinkDrop_IsAcceptedAnywhereOnThePage()
    {
        var script = Read("Scripts", "files", "fileUpload.ts");
        var init = Regex.Match(script, @"function initPublicDrop\(.*?\n    \}", RegexOptions.Singleline);

        Assert.True(init.Success, "initPublicDrop not found");
        Assert.DoesNotContain("zone.addEventListener(", init.Value);
        Assert.Contains("document.addEventListener('dragover'", init.Value);
        Assert.Contains("document.addEventListener('drop'", init.Value);
    }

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
