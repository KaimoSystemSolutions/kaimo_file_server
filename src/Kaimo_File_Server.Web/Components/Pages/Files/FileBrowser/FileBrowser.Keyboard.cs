using Kaimo_File_Server.Core.Domain;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace Kaimo_File_Server.Web.Components.Pages.Files.FileBrowser;

/// <summary>
/// Explorer-style keyboard shortcuts of the file list. The page-level key script
/// (Scripts/files/fileKeyboard.ts) decides which keys belong to the list and calls in here;
/// every entry point ignores the key while a dialog or the context menu owns the keyboard.
/// </summary>
public partial class FileBrowser
{
    /// <summary>
    /// Keyboard navigation of the file list: arrows, Home/End and PageUp/PageDown move the
    /// selection (Shift extends it from the anchor), Enter opens the single selected entry
    /// like a double-click, Backspace (and Alt+Up) opens the parent folder. Returns the new
    /// cursor row so JavaScript can scroll it into view.
    /// </summary>
    [JSInvokable]
    public async Task<object?> OnListNavigationKey(string key, bool shift, double viewportHeight)
    {
        if (IsOverlayOpen)
            return null;

        if (key == "Enter")
        {
            if (_selectedItems.Count == 1)
                await InvokeAsync(() => OnItemActivate(_selectedItems.First()));
            return null;
        }

        if (key == "Backspace")
        {
            if (ShowParentRow)
                await InvokeAsync(NavigateUp);
            return null;
        }

        var entries = SortedEntries;
        if (entries.Count == 0)
            return null;

        var pageRows = (int)(viewportHeight / ItemHeightPx) - 1;
        return await MoveCursorAsync(entries, NavigationIndex(key, CursorIndex(entries), entries.Count, pageRows), shift);
    }

    /// <summary>
    /// Type-ahead: selects the entry whose displayed name starts with what the user typed
    /// (the script collects keystrokes until a short pause), like Windows Explorer.
    /// </summary>
    [JSInvokable]
    public async Task<object?> SelectByTypeAhead(string prefix)
    {
        if (IsOverlayOpen)
            return null;

        var entries = SortedEntries;
        var index = TypeAheadIndex(entries.Select(VM.DisplayNameOf).ToList(), CursorIndex(entries), prefix);
        return index < 0 ? null : await MoveCursorAsync(entries, index, shift: false);
    }

    /// <summary>Alt+Enter: opens the properties dialog of the selection.</summary>
    [JSInvokable]
    public Task OpenPropertiesFromShortcut()
    {
        if (IsOverlayOpen || !VM.Capabilities.HasProperties || _selectedItems.Count == 0)
            return Task.CompletedTask;

        return InvokeAsync(() => _selectedItems.Count == 1
            ? OpenPropertiesDialog(_selectedItems.First())
            : OpenPropertiesDialog(_selectedItems.ToList()));
    }

    /// <summary>
    /// Context-menu key or Shift+F10: opens the context menu of the selection (or of the
    /// folder when nothing is selected) at the viewport point the script computed.
    /// </summary>
    [JSInvokable]
    public Task OpenContextMenuFromShortcut(double x, double y)
    {
        if (IsOverlayOpen)
            return Task.CompletedTask;

        return InvokeAsync(() => _contextMenuComponent.OnItemContextMenu(new MouseEventArgs { ClientX = x, ClientY = y }));
    }

    /// <summary>F5: reloads the open folder instead of the whole page.</summary>
    [JSInvokable]
    public Task RefreshFromShortcut()
        => IsOverlayOpen ? Task.CompletedTask : InvokeAsync(Refresh);

    /// <summary>
    /// Ctrl+Shift+N: opens the create-folder dialog, provided the folder is writable.
    /// </summary>
    [JSInvokable]
    public Task OpenCreateFolderFromShortcut()
    {
        if (IsOverlayOpen || !VM.Capabilities.CanCreateDirectory)
            return Task.CompletedTask;

        return InvokeAsync(ShowCreateFolderDialog);
    }

    /// <summary>
    /// Target row of a navigation key, clamped to the list. <paramref name="current"/> is -1
    /// when no entry has the cursor; an unknown key keeps the cursor where it is.
    /// </summary>
    internal static int NavigationIndex(string key, int current, int count, int pageRows)
    {
        var page = Math.Max(1, pageRows);
        var next = key switch
        {
            "Home" => 0,
            "End" => count - 1,
            "ArrowDown" => current + 1,
            "ArrowUp" => current < 0 ? 0 : current - 1,
            "PageDown" => current + page,
            "PageUp" => current < 0 ? 0 : current - page,
            _ => current,
        };
        return Math.Clamp(next, 0, count - 1);
    }

    /// <summary>
    /// Index of the first name starting with <paramref name="prefix"/> (case-insensitive), or -1.
    /// A single letter, also typed repeatedly, searches after the cursor so repeating it cycles
    /// through the matches; a longer prefix keeps the cursor entry while it still matches.
    /// </summary>
    internal static int TypeAheadIndex(IReadOnlyList<string> names, int current, string prefix)
    {
        if (names.Count == 0 || prefix.Length == 0)
            return -1;

        var cycling = prefix.All(c => char.ToUpperInvariant(c) == char.ToUpperInvariant(prefix[0]));
        if (cycling)
            prefix = prefix[..1];
        var start = cycling ? current + 1 : Math.Max(current, 0);

        for (var offset = 0; offset < names.Count; offset++)
        {
            var index = (start + offset) % names.Count;
            if (names[index].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return index;
        }
        return -1;
    }

    /// <summary>
    /// The cursor row while it is still selected, otherwise the last selected entry
    /// (e.g. a search hit or marquee), otherwise -1.
    /// </summary>
    private int CursorIndex(List<FileMetadata> entries)
    {
        var cursor = _cursorItem is not null && _selectedItems.Contains(_cursorItem)
            ? _cursorItem
            : _selectedItems.LastOrDefault();
        return cursor is null ? -1 : entries.IndexOf(cursor);
    }

    private async Task<object> MoveCursorAsync(List<FileMetadata> entries, int next, bool shift)
    {
        _cursorItem = entries[next];

        var anchorIndex = _anchorItem is null ? -1 : entries.IndexOf(_anchorItem);
        if (!shift || anchorIndex < 0 || !_selectedItems.Contains(_anchorItem!))
        {
            _anchorItem = _cursorItem;
            anchorIndex = next;
        }

        _selectedItems.Clear();
        if (shift)
            _selectedItems.UnionWith(entries.GetRange(Math.Min(anchorIndex, next), Math.Abs(next - anchorIndex) + 1));
        else
            _selectedItems.Add(_cursorItem);

        await InvokeAsync(StateHasChanged);
        return new { path = RowKey(_cursorItem), index = next, itemHeight = ItemHeightPx, hasParent = VM.HasParent };
    }
}
