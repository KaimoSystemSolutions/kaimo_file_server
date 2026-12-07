using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Services.CloudSync;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>
/// Delta tree of the selected run, built from its already loaded items: folder rows sum their
/// descendants, a folder action (created/deleted/moved folder) folds the same action below it
/// into one row, and the filters work client-side.
/// </summary>
public sealed partial class SyncHistoryViewModel
{
    private readonly HashSet<SyncRunAction> _shownActions =
        [SyncRunAction.Created, SyncRunAction.Changed, SyncRunAction.Moved, SyncRunAction.Deleted];

    /// <summary>An array, so the page can hand it to <c>Virtualize</c> (which takes an ICollection).</summary>
    public SyncChangeRow[] Rows { get; private set; } = [];

    /// <summary>Sums of all changes of the run (failures excluded), before filtering.</summary>
    public SyncChangeCounts Totals { get; private set; }

    /// <summary>Recorded changes (rows, not weighted) and failures of the run, for the tab labels.</summary>
    public int ChangeCount { get; private set; }
    public int FailureCount { get; private set; }

    public IReadOnlyList<SyncRunItem> Moves { get; private set; } = [];
    public IReadOnlyList<SyncProblemGroup> Problems { get; private set; } = [];

    public SyncRunDirection? DirectionFilter { get; private set; }
    public string PathFilter { get; private set; } = "";
    public bool CollapseFolderActions { get; private set; } = true;

    public bool IsActionShown(SyncRunAction action) => _shownActions.Contains(action);

    private HashSet<string> _movedFolders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A row the pairing moved along with a moved folder (not matched on its own).</summary>
    public bool IsInMovedFolder(SyncRunItem item) => Ancestors(item.Path).Any(_movedFolders.Contains);

    public void ToggleAction(SyncRunAction action)
    {
        if (!_shownActions.Remove(action))
            _shownActions.Add(action);
        RebuildTree();
    }

    public void SetDirection(SyncRunDirection? direction)
    {
        DirectionFilter = direction;
        RebuildTree();
    }

    public void SetPathFilter(string? text)
    {
        PathFilter = text?.Trim() ?? "";
        RebuildTree();
    }

    public void SetCollapseFolderActions(bool collapse)
    {
        CollapseFolderActions = collapse;
        RebuildTree();
    }

    private void RebuildTree()
    {
        var changes = Items.Where(item => item.Action != SyncRunAction.Failed).ToArray();
        ChangeCount = changes.Length;
        FailureCount = Items.Count - changes.Length;
        Totals = changes.Aggregate(new SyncChangeCounts(), (sum, item) => sum.Add(item.Action, Weight(item)));
        Moves = changes.Where(item => item.Action == SyncRunAction.Moved)
            .OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        _movedFolders = Moves.Where(item => item.IsDirectory)
            .Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Problems = Items.Where(item => item.Action == SyncRunAction.Failed)
            .GroupBy(item => (Operation: item.FailureOperation, Reason: item.Reason ?? ""))
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key.Operation)
            .Select(group => new SyncProblemGroup(group.Key.Operation, group.Key.Reason,
                group.OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ToArray()))
            .ToArray();
        Rows = BuildRows(changes.Where(Matches).ToArray());
    }

    private bool Matches(SyncRunItem item)
        => _shownActions.Contains(item.Action)
           && (DirectionFilter is null || item.Direction == DirectionFilter)
           && (PathFilter.Length == 0
               || item.Path.Contains(PathFilter, StringComparison.OrdinalIgnoreCase)
               || item.OldPath?.Contains(PathFilter, StringComparison.OrdinalIgnoreCase) == true);

    private SyncChangeRow[] BuildRows(SyncRunItem[] items)
    {
        var folderActions = CollapseFolderActions
            ? items.Where(item => item.IsDirectory && item.Action != SyncRunAction.Changed)
                .GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase)
            : [];

        // Path → (item, counts, folded rows). Synthesized folders carry no item.
        var nodes = new Dictionary<string, (SyncRunItem? Item, SyncChangeCounts Counts, int Collapsed)>(StringComparer.OrdinalIgnoreCase);
        var hidden = new List<(SyncRunItem Item, string FoldedInto)>();
        foreach (var item in items)
        {
            string? folder = FoldingAncestor(item, folderActions);
            if (folder is null)
                nodes[item.Path] = (item, default, 0);
            else
                hidden.Add((item, folder));
        }
        foreach (var (_, folder) in hidden)
            nodes[folder] = nodes[folder] with { Collapsed = nodes[folder].Collapsed + 1 };
        foreach (var path in nodes.Keys.ToArray())
            foreach (var ancestor in Ancestors(path))
                nodes.TryAdd(ancestor, (null, default, 0));

        foreach (var item in items)
        {
            int weight = Weight(item);
            if (nodes.TryGetValue(item.Path, out var own) && own.Item == item)
                nodes[item.Path] = own with { Counts = own.Counts.Add(item.Action, weight) };
            // Folders between a folded item and its folding folder have no row.
            foreach (var ancestor in Ancestors(item.Path))
                if (nodes.TryGetValue(ancestor, out var node))
                    nodes[ancestor] = node with { Counts = node.Counts.Add(item.Action, weight) };
        }

        return OrderTree(nodes
            .Select(node => new SyncChangeRow(
                node.Key,
                node.Key[(node.Key.LastIndexOf('/') + 1)..],
                node.Key.Count(c => c == '/'),
                node.Value.Item?.IsDirectory ?? true,
                node.Value.Item,
                node.Value.Counts,
                node.Value.Collapsed))
            .ToArray());
    }

    /// <summary>
    /// The outermost folder action above the item with the same action and direction. Never
    /// a nearer one: a nested folder action is itself folded into the outer one, so it has no row.
    /// </summary>
    private static string? FoldingAncestor(SyncRunItem item, Dictionary<string, SyncRunItem> folderActions)
    {
        if (folderActions.Count == 0)
            return null;
        string? outermost = null;
        foreach (var ancestor in Ancestors(item.Path))
            if (folderActions.TryGetValue(ancestor, out var folder)
                && folder.Action == item.Action && folder.Direction == item.Direction)
                outermost = ancestor;
        return outermost;
    }

    /// <summary>Parent paths, nearest first.</summary>
    private static IEnumerable<string> Ancestors(string path)
    {
        for (int slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
            yield return path[..slash];
    }

    private static int Weight(SyncRunItem item) => SyncChangeCounts.Weight(item);
}
