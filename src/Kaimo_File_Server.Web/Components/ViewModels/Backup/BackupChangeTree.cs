using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Infrastructure.Backup.Restic;

namespace Kaimo_File_Server.Web.Components.ViewModels.Backup;

/// <summary>
/// Builds the changes tree of a backup point from its listed changes, with the rules of the sync
/// history's delta tree (<see cref="SyncHistoryViewModel"/>): folder rows sum the changes below
/// them and fold, chains of single folders share one row, a folder created or removed as a whole
/// starts folded, the kind filter is additive and a search opens every folder with a match.
/// Restic reports no sizes per entry, so the tree has none.
/// </summary>
public static class BackupChangeTree
{
    /// <summary>Display order of the kinds (filter buttons, chips, sorting by change).</summary>
    public static readonly BackupChangeKind[] KindOrder = [BackupChangeKind.Added, BackupChangeKind.Modified, BackupChangeKind.Removed];

    /// <summary>The sync change type whose chip, icon and colour show a backup change kind.</summary>
    public static SyncRunAction ToAction(BackupChangeKind kind) => kind switch
    {
        BackupChangeKind.Added => SyncRunAction.Created,
        BackupChangeKind.Removed => SyncRunAction.Deleted,
        _ => SyncRunAction.Changed,
    };

    /// <summary>Same cycle as the file browser header: descending, ascending, off.</summary>
    public static (BackupChangeColumn? Column, bool Descending) NextSort(BackupChangeColumn? current, bool descending, BackupChangeColumn clicked)
        => current != clicked ? (clicked, true)
            : descending ? (clicked, false)
            : (null, false);

    public static BackupChangeRow[] Build(IEnumerable<BackupChange> items, BackupChangeTreeQuery query, Func<string, string>? displayPath = null)
    {
        displayPath ??= path => path;
        var text = query.Text.Trim();
        var root = new Node("", "");
        var nodes = new Dictionary<string, Node>(StringComparer.Ordinal) { [""] = root };
        Node At(string path)
        {
            if (nodes.TryGetValue(path, out var node))
                return node;
            At(Parent(path)).Children.Add(nodes[path] = node = new Node(path, LastSegment(displayPath(path))));
            return node;
        }

        foreach (var change in items.Where(c => Matches(c, query.Kinds, text, displayPath)))
        {
            var node = At(change.Path);
            node.Change = change;
            node.Counts = Plus(node.Counts, change.Kind);
            for (var folder = change.Path; folder.Length > 0;)
            {
                folder = Parent(folder);
                nodes[folder].Counts = Plus(nodes[folder].Counts, change.Kind);
                nodes[folder].Inside++;
            }
        }

        var rows = new List<BackupChangeRow>();
        AddRows(rows, root, depth: 0, query, searching: text.Length > 0);
        return [.. rows];
    }

    private static bool Matches(BackupChange change, IReadOnlySet<BackupChangeKind> kinds, string text, Func<string, string> displayPath)
        => (kinds.Count == 0 || kinds.Contains(change.Kind))
           && (text.Length == 0
               || change.Path.Contains(text, StringComparison.CurrentCultureIgnoreCase)
               || displayPath(change.Path).Contains(text, StringComparison.CurrentCultureIgnoreCase));

    private static void AddRows(List<BackupChangeRow> rows, Node parent, int depth, BackupChangeTreeQuery query, bool searching)
    {
        foreach (var child in Sorted(parent.Children, query))
        {
            var node = child;
            var prefix = "";
            while (node.Change is null && node.Children is [{ IsFolder: true } only])
            {
                prefix += node.Name + " / ";
                node = only;
            }
            bool hasChildren = node.Children.Count > 0;
            bool collapsed = hasChildren
                && (query.Collapsed.TryGetValue(node.Path, out var chosen) ? chosen : !searching && StartsCollapsed(node));
            rows.Add(new BackupChangeRow(node.Path, prefix, node.Name, depth, node.IsFolder, node.Change,
                node.Counts, node.Inside, hasChildren, collapsed));
            if (!collapsed)
                AddRows(rows, node, depth + 1, query, searching);
        }
    }

    /// <summary>A folder created or removed as a whole says it all in one row, unless something else happened inside.</summary>
    private static bool StartsCollapsed(Node node)
        => node.Change is { IsDirectory: true } change
           && node.Counts.CountOf(ToAction(change.Kind)) == node.Counts.Total;

    /// <summary>
    /// Siblings per level, so the tree stays intact. Folders stay grouped before the files; a
    /// descending sort turns the whole order round, so they end up grouped after them. Ties keep
    /// the name order.
    /// </summary>
    private static IEnumerable<Node> Sorted(List<Node> siblings, BackupChangeTreeQuery query)
    {
        bool descending = query.SortColumn is not null && query.SortDescending;
        Func<Node, int> group = node => node.IsFolder ? 0 : 1;
        var ordered = descending ? siblings.OrderByDescending(group) : siblings.OrderBy(group);

        if (query.SortColumn == BackupChangeColumn.Change)
        {
            Func<Node, int> byKind = node => node.Change is { } change
                ? Array.IndexOf(KindOrder, change.Kind)
                : Array.FindIndex(KindOrder, kind => node.Counts.CountOf(ToAction(kind)) > 0);
            ordered = descending ? ordered.ThenByDescending(byKind) : ordered.ThenBy(byKind);
        }

        return query.SortColumn == BackupChangeColumn.Name && descending
            ? ordered.ThenByDescending(node => node.Name, StringComparer.OrdinalIgnoreCase)
            : ordered.ThenBy(node => node.Name, StringComparer.OrdinalIgnoreCase);
    }

    private static SyncChangeCounts Plus(SyncChangeCounts counts, BackupChangeKind kind) => kind switch
    {
        BackupChangeKind.Added => counts with { Created = counts.Created + 1 },
        BackupChangeKind.Removed => counts with { Deleted = counts.Deleted + 1 },
        _ => counts with { Changed = counts.Changed + 1 },
    };

    private static string Parent(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
    }

    private static string LastSegment(string path) => path[(path.LastIndexOf('/') + 1)..];

    private sealed class Node(string path, string name)
    {
        public string Path { get; } = path;
        public string Name { get; } = name;
        public BackupChange? Change { get; set; }
        public SyncChangeCounts Counts { get; set; }

        /// <summary>Shown changes below this folder.</summary>
        public int Inside { get; set; }

        public List<Node> Children { get; } = [];
        public bool IsFolder => Children.Count > 0 || Change is null or { IsDirectory: true };
    }
}
