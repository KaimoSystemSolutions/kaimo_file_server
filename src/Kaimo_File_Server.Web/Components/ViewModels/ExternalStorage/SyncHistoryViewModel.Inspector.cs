using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>Inspector of the selected tree row: its recorded change and the path's history across runs.</summary>
public sealed partial class SyncHistoryViewModel
{
    public const int PathHistorySize = 20;

    public SyncChangeRow? SelectedRow { get; private set; }
    public IReadOnlyList<SyncPathHistoryEntry> PathHistory { get; private set; } = [];

    /// <summary>Compares the entry, not the path: a path can have two entries in one run.</summary>
    public bool IsSelected(SyncChangeRow row) => SelectedRow is { } selected && row.Item is not null && selected.Item == row.Item;

    /// <summary>
    /// A click on a row: opens its details, or closes them when they are open. A folder that only
    /// holds changes has no details and is folded instead.
    /// </summary>
    public async Task SelectRowAsync(SyncChangeRow row)
    {
        if (row.Item is null)
        {
            ToggleFolder(row);
            return;
        }
        PathHistory = [];
        if (IsSelected(row))
        {
            SelectedRow = null;
            return;
        }
        SelectedRow = row;
        try
        {
            var history = await runs.GetPathHistoryAsync(DefinitionId, row.Path, PathHistorySize);
            // Another row may have been selected while the query ran.
            if (SelectedRow == row)
                PathHistory = history;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Unable to load the history of {Path} in sync {SyncId}", row.Path, DefinitionId);
        }
    }
}
