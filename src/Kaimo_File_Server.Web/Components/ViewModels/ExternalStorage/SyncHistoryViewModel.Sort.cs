using Kaimo_File_Server.Core.Domain;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>Sortable columns of the delta tree.</summary>
public enum SyncTreeColumn { Name, Change, Direction, Size }

/// <summary>
/// Column sorting of the delta tree. Same cycle as the file browser header (descending,
/// ascending, off); siblings are sorted per hierarchy level, so the tree stays intact.
/// Off is the name order. Ties fall back to the name.
/// </summary>
public sealed partial class SyncHistoryViewModel
{
    /// <summary>Display order of the change types (filter buttons, chips); not the enum order.</summary>
    public static readonly SyncRunAction[] ActionOrder =
        [SyncRunAction.Failed, SyncRunAction.Created, SyncRunAction.Changed, SyncRunAction.Moved, SyncRunAction.Deleted];

    public SyncTreeColumn? SortColumn { get; private set; }
    public bool SortDescending { get; private set; }

    public void ToggleSort(SyncTreeColumn column)
    {
        if (SortColumn != column)
            (SortColumn, SortDescending) = (column, true);
        else if (SortDescending)
            SortDescending = false;
        else
            SortColumn = null;
        RebuildRows();
    }

    private IEnumerable<Node> Sorted(List<Node> siblings)
    {
        var byName = siblings.OrderBy(node => node.Name, StringComparer.OrdinalIgnoreCase);
        if (SortColumn is not { } column || column == SyncTreeColumn.Name)
            return SortColumn is null || !SortDescending ? byName
                : siblings.OrderByDescending(node => node.Name, StringComparer.OrdinalIgnoreCase);

        Func<Node, long?> key = column switch
        {
            SyncTreeColumn.Change => node => node.Item is { } item
                ? Array.IndexOf(ActionOrder, item.Action)
                : Array.FindIndex(ActionOrder, action => node.Counts.CountOf(action) > 0),
            SyncTreeColumn.Direction => node => (long?)node.Item?.Direction,
            _ => node => node.Size
        };
        // Stable sort on top of the name order: equal keys keep their names ascending.
        return SortDescending ? byName.OrderByDescending(key) : byName.OrderBy(key);
    }
}
