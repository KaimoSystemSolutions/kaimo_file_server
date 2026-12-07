using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>Inspector of the selected tree row: before/after values and the path's history across runs.</summary>
public sealed partial class SyncHistoryViewModel
{
    public const int PathHistorySize = 20;

    public SyncChangeRow? SelectedRow { get; private set; }
    public IReadOnlyList<SyncPathHistoryEntry> PathHistory { get; private set; } = [];

    public async Task SelectRowAsync(SyncChangeRow row)
    {
        SelectedRow = row;
        PathHistory = [];
        if (row.Item is null)
            return;
        try
        {
            PathHistory = await runs.GetPathHistoryAsync(DefinitionId, row.Path, PathHistorySize);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Unable to load the history of {Path} in sync {SyncId}", row.Path, DefinitionId);
        }
    }

    /// <summary>Selects an entry from the moves list; its tree row may be filtered out.</summary>
    public Task SelectItemAsync(SyncRunItem item)
        => SelectRowAsync(Rows.FirstOrDefault(row => row.Item == item)
            ?? new SyncChangeRow(item.Path, item.Path[(item.Path.LastIndexOf('/') + 1)..], 0,
                item.IsDirectory, item, SyncChangeCounts.Of(item), 0));

    public void ClearSelection()
    {
        SelectedRow = null;
        PathHistory = [];
    }

    public static bool SizeDiffers(SyncRunItem item)
        => item.SizeBefore is not null && item.SizeAfter is not null && item.SizeBefore != item.SizeAfter;

    public static bool ModifiedDiffers(SyncRunItem item)
        => item.ModifiedBeforeUtc is not null && item.ModifiedAfterUtc is not null
           && item.ModifiedBeforeUtc != item.ModifiedAfterUtc;
}
