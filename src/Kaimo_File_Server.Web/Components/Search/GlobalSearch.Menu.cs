using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Search;
using Kaimo_File_Server.Web.DynamicHelpers;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace Kaimo_File_Server.Web.Components.Search;

/// <summary>
/// Right-click menu of a hit in the dropdown: go to it, or exclude it from the own search (same
/// warning dialog as the results page). Rendered through the shared <c>ContextMenu</c> component.
/// </summary>
public partial class GlobalSearch
{
    private FileDocument? _menuHit;
    private (double X, double Y) _menuAt;
    private ElementReference _menuRef;
    private bool _menuNeedsReposition;
    private SearchExcludeConfirm _excludeConfirm = default!;
    private int _activeBeforeMenu = -1;

    private void OpenHitMenu(MouseEventArgs e, FileDocument hit)
    {
        // The right-clicked hit looks selected (same look as the keyboard selection) while the menu
        // is open: its backdrop covers the row, so the hover highlight would vanish. Closing the
        // menu gives back the previous selection, so hover marks rows again.
        if (_menuHit is null)
            _activeBeforeMenu = _activeIndex;
        _activeIndex = _fileResults.IndexOf(hit);
        _menuHit = hit;
        _menuAt = (e.ClientX, e.ClientY);
        _menuNeedsReposition = true;
    }

    private void CloseHitMenu()
    {
        if (_menuHit is null)
            return;
        _menuHit = null;
        _activeIndex = _activeBeforeMenu;
    }

    private List<ContextMenuItem> HitMenuItems(FileDocument hit)
    {
        var builder = new ContextMenuBuilder().AddHeader(hit.FileName);
        builder.Add(hit.IsDirectory ? Resources.Web_SearchResults_OpenFolder : Resources.Web_Search_GoToFile, "folder.svg", () =>
        {
            CloseHitMenu();
            NavigateToFile(hit);
            return Task.CompletedTask;
        });
        // A virtual share is walked by name, not searched through the index: exclusions do not apply there.
        builder.AddIf(_hitsVirtualShareId is null && hit.HiddenReason == SearchHiddenReason.None,
            Resources.Web_Search_Exclude, "eye-off.svg", () =>
            {
                // The item runs inside the ContextMenu component: re-render the bar so the menu closes.
                CloseHitMenu();
                StateHasChanged();
                _excludeConfirm.Open(SearchExcludeTarget.Of(hit));
                return Task.CompletedTask;
            });
        return builder.Build();
    }

    // The hidden item drops out (or, with "Show hidden", gets its badge).
    private async Task OnExcludedAsync()
    {
        if (_searchQuery.Length < 2)
            return;
        _dropdownVisible = true;
        await RunSearchNow();
    }
}
