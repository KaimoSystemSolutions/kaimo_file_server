using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Services.CloudSync;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>Number of changed entries per action in a subtree of the delta tree.</summary>
public readonly record struct SyncChangeCounts(int Created, int Changed, int Moved, int Deleted)
{
    public int Total => Created + Changed + Moved + Deleted;

    public bool IsEmpty => Total == 0;

    /// <summary>The count of one action; 0 for actions without a counter (failed).</summary>
    public int CountOf(SyncRunAction action) => action switch
    {
        SyncRunAction.Created => Created,
        SyncRunAction.Changed => Changed,
        SyncRunAction.Moved => Moved,
        SyncRunAction.Deleted => Deleted,
        _ => 0
    };

    /// <summary>The share of one entry: a deleted folder is recorded without its children and
    /// counts its former content; a moved folder's children have rows of their own.</summary>
    public static SyncChangeCounts Of(SyncRunItem item) => new SyncChangeCounts().Add(item.Action, Weight(item));

    public static int Weight(SyncRunItem item)
        => 1 + (item.Action == SyncRunAction.Deleted ? item.ChildCount ?? 0 : 0);

    /// <summary>Entries inside a folder row: folded rows, else the recorded former content.</summary>
    public static int Inside(SyncChangeRow row) => Math.Max(row.CollapsedCount, row.Item?.ChildCount ?? 0);

    public SyncChangeCounts Add(SyncRunAction action, int weight) => action switch
    {
        SyncRunAction.Created => this with { Created = Created + weight },
        SyncRunAction.Changed => this with { Changed = Changed + weight },
        SyncRunAction.Moved => this with { Moved = Moved + weight },
        SyncRunAction.Deleted => this with { Deleted = Deleted + weight },
        _ => this
    };
}

/// <summary>
/// One row of the delta tree. <see cref="Item"/> is <c>null</c> for a folder that only holds
/// changes; <see cref="CollapsedCount"/> counts descendant rows folded into a folder action.
/// </summary>
public sealed record SyncChangeRow(
    string Path,
    string Name,
    int Depth,
    bool IsFolder,
    SyncRunItem? Item,
    SyncChangeCounts Counts,
    int CollapsedCount);

/// <summary>Failed entries of one run sharing operation and reason.</summary>
public sealed record SyncProblemGroup(SyncFailureOperation? Operation, string Reason, IReadOnlyList<SyncRunItem> Items);

/// <summary>A deleted sync with the name of the user who deleted it, if still known.</summary>
public sealed record DeletedSyncEntry(SyncRun Record, string? DeletedBy);
