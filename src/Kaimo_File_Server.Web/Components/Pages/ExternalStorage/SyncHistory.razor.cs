using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Language;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Kaimo_File_Server.Web.Components.Pages.ExternalStorage;

/// <summary>
/// Change history of one sync (also of a deleted one): the run strip, the filters and the delta
/// tree of the selected run with the inspector beside it. Links name the sync in their address, so
/// they also open in a new tab; the page then replaces it with the plain <see cref="Route"/> and
/// keeps the sync in the browser's history entry, like the search results page: back, forward and
/// reload still know it. The id is client-controlled either way; the view model checks access.
/// </summary>
public partial class SyncHistory
{
    private const string Route = "/external-storage/syncs/history";

    /// <summary>The sync of a link; <c>null</c> on the plain address.</summary>
    [Parameter] public Guid? Id { get; set; }

    private Guid? _syncId;

    protected override async Task OnParametersSetAsync()
    {
        if (Id is not null)
            return; // replaced by the plain address once rendered

        if (!Guid.TryParse(Nav.HistoryEntryState ?? await ReadHistoryStateAsync(), out var id))
        {
            // Typed or bookmarked without a sync: pick one in the list.
            Nav.NavigateTo("/external-storage?tab=syncs", replace: true);
            return;
        }
        if (id == _syncId)
            return;
        _syncId = id;
        await VM.LoadAsync(id);
    }

    // Not before the first render: on a directly opened link the router only takes over then, and
    // an earlier navigation would reload the page and lose the state.
    protected override void OnAfterRender(bool firstRender)
    {
        if (Id is { } linked)
            Nav.NavigateTo(Route, new NavigationOptions { ReplaceHistoryEntry = true, HistoryEntryState = linked.ToString() });
    }

    /// <summary>After a reload Blazor does not hand the history entry's state to .NET.</summary>
    private async Task<string?> ReadHistoryStateAsync()
    {
        try { return await JS.InvokeAsync<string?>("kaimoGlobalSearch.historyState"); }
        catch (JSException) { return null; }
        catch (JSDisconnectedException) { return null; }
    }

    /// <summary>The sync as recorded by the selected run, or by its deletion.</summary>
    private SyncRun? Snapshot => VM.SelectedRun ?? VM.DeletionRecord;

    private string BackHref => VM.DeletionRecord is null
        ? $"/external-storage?sync={_syncId}"
        : "/external-storage/syncs/deleted";

    private string DeletionText(SyncRun deletion)
        => VM.DeletedByName is { } name
            ? string.Format(R("Web_SyncHistory_DeletedBy"), DateFmt.FormatDateTime(deletion.StartedAtUtc), name)
            : string.Format(R("Web_SyncHistory_DeletedAt"), DateFmt.FormatDateTime(deletion.StartedAtUtc));

    private static string R(string key) => Resources.ResourceManager.GetString(key) ?? key;
}
