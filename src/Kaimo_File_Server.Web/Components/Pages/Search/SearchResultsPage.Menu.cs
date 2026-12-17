using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Search;
using Kaimo_File_Server.Web.Components.Search;
using Kaimo_File_Server.Web.DynamicHelpers;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace Kaimo_File_Server.Web.Components.Pages.Search;

/// <summary>
/// Right-click menu of the results page. It renders through the file browser's
/// <c>ContextMenu</c> component (same look), but with only the entries that apply to the
/// selected item; it is not part of the configurable file-browser menu.
/// </summary>
public partial class SearchResultsPage
{
    private SearchTreeNode? _menuNode;
    private (double X, double Y) _menuAt;
    private ElementReference _menuRef;
    private bool _menuNeedsReposition;

    private void OpenMenu(MouseEventArgs e, SearchTreeNode node)
    {
        Select(node);
        _menuNode = node;
        _menuAt = (e.ClientX, e.ClientY);
        _menuNeedsReposition = true;
    }

    private void CloseMenu() => _menuNode = null;

    private List<ContextMenuItem> MenuItems(SearchTreeNode node)
    {
        var builder = new ContextMenuBuilder().AddHeader(node.Name);
        builder.AddIf(CanPreview(node), Resources.Web_Search_OpenFile, "eye.svg", async () =>
        {
            CloseMenu();
            await PreviewAsync(node);
        });
        builder.Add(node.IsDirectory ? ShowInFolderLabel(node) : Resources.Web_Search_GoToFile, "folder.svg", () =>
        {
            ShowInFolder(node);
            return Task.CompletedTask;
        });
        // Any folder of the tree (also one that only leads to hits, or a share root) and any hit
        // that is not hidden yet (with "Show hidden" on, hidden hits are listed too).
        builder.AddIf(SearchExcludeTarget.CanExclude(node), Resources.Web_Search_Exclude, "eye-off.svg", () =>
        {
            // The menu item runs inside the ContextMenu component: re-render the page so the menu closes.
            CloseMenu();
            StateHasChanged();
            _excludeConfirm.Open(SearchExcludeTarget.Of(node));
            return Task.CompletedTask;
        });
        return builder.Build();
    }

    private SearchExcludeConfirm _excludeConfirm = default!;

    // The hidden item drops out (or, with "Show hidden", gets its badge): search again, keeping the view.
    private Task OnExcludedAsync() => SearchAsync(_request, keepView: true);

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        try
        {
            if (_menuNode is not null && _menuNeedsReposition)
            {
                _menuNeedsReposition = false;
                // Keeps a menu opened near the viewport edge fully on screen (same helper as the browser).
                await JS.InvokeVoidAsync("contextMenu.reposition", _menuRef);
            }
            if (_revealSelection)
            {
                _revealSelection = false;
                await JS.InvokeVoidAsync("kaimoGlobalSearch.revealTreeSelection");
            }
        }
        catch (JSDisconnectedException)
        {
        }
    }
}
