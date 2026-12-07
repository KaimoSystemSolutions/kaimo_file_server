using Kaimo_File_Server.Core.Domain;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>Sortable columns of the delta tree.</summary>
public enum SyncTreeColumn { Name, Change, Direction, Before, After, Delta }

/// <summary>
/// Column sorting of the delta tree. Same cycle as the file browser header (descending,
/// ascending, off); siblings are sorted per hierarchy level, so the tree stays intact.
/// Off is the name order. Ties fall back to the name.
/// </summary>
public sealed partial class SyncHistoryViewModel
{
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
        RebuildTree();
    }

    /// <summary>Depth-first walk: each folder's children directly below it, in the chosen order.</summary>
    private SyncChangeRow[] OrderTree(IReadOnlyCollection<SyncChangeRow> rows)
    {
        var children = rows.ToLookup(row => Parent(row.Path), StringComparer.OrdinalIgnoreCase);
        var result = new List<SyncChangeRow>(rows.Count);
        void Walk(string parent)
        {
            foreach (var row in Sorted(children[parent]))
            {
                result.Add(row);
                Walk(row.Path);
            }
        }
        Walk("");
        return [.. result];
    }

    private IEnumerable<SyncChangeRow> Sorted(IEnumerable<SyncChangeRow> siblings)
    {
        var byName = siblings.OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase);
        if (SortColumn is not { } column || column == SyncTreeColumn.Name)
            return SortColumn is null || !SortDescending ? byName
                : siblings.OrderByDescending(row => row.Name, StringComparer.OrdinalIgnoreCase);

        Func<SyncChangeRow, long?> key = column switch
        {
            SyncTreeColumn.Change => row => Array.IndexOf(ActionOrder, row.Item?.Action ?? FirstAction(row.Counts)),
            SyncTreeColumn.Direction => row => (long?)row.Item?.Direction,
            SyncTreeColumn.Before => row => row.Item?.SizeBefore,
            SyncTreeColumn.After => row => row.Item?.SizeAfter,
            _ => row => row.Item is { SizeBefore: { } before, SizeAfter: { } after } ? after - before : null
        };
        // Stable sort on top of the name order: equal keys keep their names ascending.
        return SortDescending ? byName.OrderByDescending(key) : byName.OrderBy(key);
    }

    /// <summary>Display order of the change types (filter buttons, chips); not the enum order.</summary>
    private static readonly SyncRunAction[] ActionOrder =
        [SyncRunAction.Created, SyncRunAction.Changed, SyncRunAction.Moved, SyncRunAction.Deleted, SyncRunAction.Failed];

    /// <summary>The first action present in a folder's sums, in display order.</summary>
    private static SyncRunAction FirstAction(SyncChangeCounts counts)
        => ActionOrder.FirstOrDefault(action => counts.CountOf(action) > 0, SyncRunAction.Failed);

    private static string Parent(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
    }
}
