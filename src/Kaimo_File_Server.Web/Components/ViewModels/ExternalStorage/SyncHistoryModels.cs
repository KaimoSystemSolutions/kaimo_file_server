using Kaimo_File_Server.Core.Domain;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>Number of entries per action (failures included) in a subtree of the delta tree.</summary>
public readonly record struct SyncChangeCounts(int Created, int Changed, int Moved, int Deleted, int Failed = 0)
{
    public int Total => Created + Changed + Moved + Deleted + Failed;

    public bool IsEmpty => Total == 0;

    public int CountOf(SyncRunAction action) => action switch
    {
        SyncRunAction.Created => Created,
        SyncRunAction.Changed => Changed,
        SyncRunAction.Moved => Moved,
        SyncRunAction.Deleted => Deleted,
        _ => Failed
    };

    /// <summary>The share of one entry: a deleted folder is recorded without its children and
    /// counts its former content; a moved folder's children have rows of their own.</summary>
    public static SyncChangeCounts Of(SyncRunItem item) => new SyncChangeCounts().Add(item);

    /// <summary>The exact counters of a run, also when its detail rows were capped.</summary>
    public static SyncChangeCounts Of(SyncRun run) => new(
        run.CreatedToLocal + run.CreatedToRemote, run.ChangedToLocal + run.ChangedToRemote,
        run.MovedGuessed, run.DeletedLocal + run.DeletedRemote, run.FailureCount);

    public SyncChangeCounts Add(SyncRunItem item) => item.Action switch
    {
        SyncRunAction.Created => this with { Created = Created + 1 },
        SyncRunAction.Changed => this with { Changed = Changed + 1 },
        SyncRunAction.Moved => this with { Moved = Moved + 1 },
        SyncRunAction.Deleted => this with { Deleted = Deleted + 1 + (item.ChildCount ?? 0) },
        _ => this with { Failed = Failed + 1 }
    };
}

/// <summary>One visible row of the delta tree.</summary>
/// <param name="Prefix">Merged parent folders in front of the name ("archive / new / "), else empty.</param>
/// <param name="Item">The recorded change; <c>null</c> for a folder that only holds changes.</param>
/// <param name="Inside">Entries inside a folder: recorded rows below it, or its former content.</param>
/// <param name="Size">Size of a file (the former one if it was deleted), or the sum of the changed files
/// below a folder; <c>null</c> when nothing is known.</param>
public sealed record SyncChangeRow(
    string Path,
    string Prefix,
    string Name,
    int Depth,
    bool IsFolder,
    SyncRunItem? Item,
    SyncChangeCounts Counts,
    int Inside,
    long? Size,
    bool HasChildren,
    bool IsCollapsed);

/// <summary>A deleted sync with the name of the user who deleted it, if still known.</summary>
public sealed record DeletedSyncEntry(SyncRun Record, string? DeletedBy);
