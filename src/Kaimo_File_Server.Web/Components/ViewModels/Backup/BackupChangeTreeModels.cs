using Kaimo_File_Server.Infrastructure.Backup.Restic;

namespace Kaimo_File_Server.Web.Components.ViewModels.Backup;

/// <summary>Sortable columns of the changes tree of a backup point.</summary>
public enum BackupChangeColumn { Name, Change }

/// <summary>
/// One visible row of the changes tree. <see cref="Path"/> is the real share-relative path;
/// <see cref="Name"/> and <see cref="Prefix"/> are shown (a home folder by its owner's name).
/// </summary>
/// <param name="Prefix">Merged parent folders of a chain of single folders, e.g. "2026 / ".</param>
/// <param name="Change">The entry's own change; <c>null</c> for a folder that only holds changes.</param>
/// <param name="Counts">Shown changes in this subtree, the row's own included, as the sync chips count them.</param>
/// <param name="Inside">Shown changes below a folder, without its own.</param>
public sealed record BackupChangeRow(
    string Path, string Prefix, string Name, int Depth, bool IsFolder, BackupChange? Change,
    SyncChangeCounts Counts, int Inside, bool HasChildren, bool IsCollapsed);

/// <summary>
/// Filters, folding and sort order of the changes tree.
/// </summary>
/// <param name="Kinds">Picked change kinds; none picked shows all.</param>
/// <param name="Text">Path search (real or shown path); a search opens every folder with a match.</param>
/// <param name="Collapsed">Folders the user folded (true) or opened (false); the others follow the default.</param>
/// <param name="SortColumn">Null: name order.</param>
public sealed record BackupChangeTreeQuery(
    IReadOnlySet<BackupChangeKind> Kinds, string Text, IReadOnlyDictionary<string, bool> Collapsed,
    BackupChangeColumn? SortColumn = null, bool SortDescending = false);
