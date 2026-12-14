using Kaimo_File_Server.Core.Domain;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>
/// Delta tree of the selected run, built from its already loaded items: folder rows sum their
/// descendants and collapse, chains of single folders share one row, failures are rows like any
/// other change, and the filters work client-side.
/// </summary>
public sealed partial class SyncHistoryViewModel
{
    /// <summary>The change types picked in the filter; none picked shows all of them.</summary>
    private readonly HashSet<SyncRunAction> _pickedActions = [];

    /// <summary>Folders the user opened or closed; all others follow <see cref="StartsCollapsed"/>.</summary>
    private readonly Dictionary<string, bool> _collapsed = new(StringComparer.OrdinalIgnoreCase);

    private HashSet<string> _movedFolders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The visible rows. An array, so the page can hand it to <c>Virtualize</c> (which takes an ICollection).</summary>
    public SyncChangeRow[] Rows { get; private set; } = [];

    /// <summary>All changes and failures of the run, before filtering.</summary>
    public SyncChangeCounts Totals { get; private set; }

    public SyncRunDirection? DirectionFilter { get; private set; }
    public string PathFilter { get; private set; } = "";

    public bool IsActionPicked(SyncRunAction action) => _pickedActions.Contains(action);

    /// <summary>A row the pairing moved along with a moved folder (not matched on its own).</summary>
    public bool IsInMovedFolder(SyncRunItem item)
    {
        for (var folder = Parent(item.Path); folder.Length > 0; folder = Parent(folder))
            if (_movedFolders.Contains(folder))
                return true;
        return false;
    }

    /// <summary>The first picked type shows only itself, every further one is added.</summary>
    public void ToggleAction(SyncRunAction action)
    {
        if (!_pickedActions.Remove(action))
            _pickedActions.Add(action);
        RebuildRows();
    }

    public void SetDirection(SyncRunDirection? direction)
    {
        DirectionFilter = direction;
        RebuildRows();
    }

    public void SetPathFilter(string? text)
    {
        PathFilter = text?.Trim() ?? "";
        // A search opens every folder with a match, whatever was closed before.
        _collapsed.Clear();
        RebuildRows();
    }

    public void ToggleFolder(SyncChangeRow row)
    {
        if (!row.HasChildren)
            return;
        _collapsed[row.Path] = !row.IsCollapsed;
        RebuildRows();
    }

    /// <summary>A new run was selected: sums, moved folders and rows start over.</summary>
    private void ResetTree()
    {
        Totals = SelectedRun is { ItemsTruncated: true } capped
            ? SyncChangeCounts.Of(capped)
            : Items.Aggregate(new SyncChangeCounts(), (sum, item) => sum.Add(item));
        _movedFolders = Items.Where(item => item is { Action: SyncRunAction.Moved, IsDirectory: true })
            .Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _collapsed.Clear();
        RebuildRows();
    }

    private void RebuildRows()
    {
        var rows = new List<SyncChangeRow>();
        AddRows(rows, BuildTree(Items.Where(Matches).OrderBy(item => item.Action == SyncRunAction.Failed)), depth: 0);
        Rows = [.. rows];
    }

    private bool Matches(SyncRunItem item)
        => (_pickedActions.Count == 0 || _pickedActions.Contains(item.Action))
           && (DirectionFilter is null || item.Direction == DirectionFilter)
           && (PathFilter.Length == 0
               || item.Path.Contains(PathFilter, StringComparison.OrdinalIgnoreCase)
               || item.OldPath?.Contains(PathFilter, StringComparison.OrdinalIgnoreCase) == true);

    private static Node BuildTree(IEnumerable<SyncRunItem> items)
    {
        var root = new Node("");
        var nodes = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase) { [""] = root };
        Node At(string path)
        {
            if (nodes.TryGetValue(path, out var node))
                return node;
            At(Parent(path)).Children.Add(nodes[path] = node = new Node(path));
            return node;
        }

        foreach (var item in items)
        {
            // A second entry of a path (a folder was created, then could not be listed) and a
            // failure of the whole run (no path) get a row of their own.
            var node = item.Path.Length > 0 ? At(item.Path) : root;
            if (node == root || node.Item is not null)
                At(Parent(item.Path)).Children.Add(node = new Node(item.Path));
            node.Item = item;
            node.Counts = node.Counts.Add(item);
            var size = item.SizeAfter ?? item.SizeBefore;
            node.Size ??= size;   // a folder may already hold the sum of its files
            for (var folder = item.Path; folder.Length > 0;)
            {
                folder = Parent(folder);
                nodes[folder].Counts = nodes[folder].Counts.Add(item);
                nodes[folder].Inside++;
                // A failed file was not changed, so it does not count.
                if (size is not null && item.Action != SyncRunAction.Failed)
                    nodes[folder].Size = (nodes[folder].Size ?? 0) + size;
            }
        }
        return root;
    }

    private void AddRows(List<SyncChangeRow> rows, Node parent, int depth)
    {
        foreach (var child in Sorted(parent.Children))
        {
            var node = child;
            var prefix = "";
            while (node.Item is null && node.Children is [{ IsFolder: true } only])
            {
                prefix += node.Name + " / ";
                node = only;
            }
            bool collapsed = node.Children.Count > 0
                && (_collapsed.TryGetValue(node.Path, out var chosen) ? chosen : StartsCollapsed(node));
            rows.Add(new SyncChangeRow(node.Path, prefix, node.Name, depth, node.IsFolder, node.Item, node.Counts,
                Math.Max(node.Inside, node.Item?.ChildCount ?? 0), node.Size, node.Children.Count > 0, collapsed));
            if (!collapsed)
                AddRows(rows, node, depth + 1);
        }
    }

    /// <summary>
    /// A folder created, moved or deleted as a whole says it all in one row, unless something
    /// else happened inside it or a search points into it.
    /// </summary>
    private bool StartsCollapsed(Node node)
        => PathFilter.Length == 0
           && node.Item is { IsDirectory: true } item
           && node.Counts.CountOf(item.Action) == node.Counts.Total;

    private static string Parent(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
    }

    private sealed class Node(string path)
    {
        public string Path { get; } = path;
        public string Name { get; } = path[(path.LastIndexOf('/') + 1)..];
        public SyncRunItem? Item { get; set; }
        public SyncChangeCounts Counts { get; set; }

        /// <summary>Recorded entries below this folder.</summary>
        public int Inside { get; set; }

        public long? Size { get; set; }

        public List<Node> Children { get; } = [];
        public bool IsFolder => Children.Count > 0 || Item is null or { IsDirectory: true };
    }
}
