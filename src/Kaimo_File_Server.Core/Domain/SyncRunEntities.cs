using Kaimo_File_Server.Core.Services.CloudSync;

namespace Kaimo_File_Server.Core.Domain;

/// <summary>What a <see cref="SyncRun"/> row stands for.</summary>
public enum SyncRunKind
{
    /// <summary>One execution of a sync.</summary>
    Run,

    /// <summary>The sync definition was deleted; the row keeps who did it and its last snapshot.</summary>
    DefinitionDeleted
}

public enum SyncRunStatus
{
    Running,
    Succeeded,
    PartiallyFailed,
    Failed,
    Interrupted,
    Cancelled
}

public enum SyncRunAction
{
    Created,
    Changed,
    Deleted,
    Moved,
    Failed
}

/// <summary>The endpoint a change was applied to.</summary>
public enum SyncRunDirection
{
    ToLocal,
    ToRemote
}

public enum SyncMoveConfidence
{
    /// <summary>Paired after the run from a delete and a create with matching size and time.</summary>
    Guessed,

    /// <summary>Reserved: reported by the provider through a stable item id.</summary>
    Certain
}

/// <summary>
/// One sync run (or deletion of a sync) with a snapshot of the definition at that time.
/// Deliberately not linked to <c>sync_definitions</c> by a foreign key, so the history
/// survives editing and deleting the sync. Counters are exact even when the detail list
/// (<see cref="SyncRunItem"/>) is capped.
/// </summary>
public sealed class SyncRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SyncDefinitionId { get; set; }
    public SyncRunKind Kind { get; set; }
    public Guid? ActorUserId { get; set; }
    public SyncRunStatus Status { get; set; }
    public DateTime StartedAtUtc { get; set; }
    public DateTime? FinishedAtUtc { get; set; }
    public string? ErrorCode { get; set; }

    // Snapshot of the definition when the run started.
    public string DisplayName { get; set; } = string.Empty;
    public SyncMode Mode { get; set; }
    public Guid LocalShareId { get; set; }
    public string LocalPath { get; set; } = string.Empty;
    public string RemotePath { get; set; } = string.Empty;
    public string ConnectionName { get; set; } = string.Empty;
    public string ProviderId { get; set; } = string.Empty;

    public int CreatedToLocal { get; set; }
    public int CreatedToRemote { get; set; }
    public int ChangedToLocal { get; set; }
    public int ChangedToRemote { get; set; }
    public int DeletedLocal { get; set; }
    public int DeletedRemote { get; set; }
    public int MovedGuessed { get; set; }
    public int FailureCount { get; set; }
    public long BytesDownloaded { get; set; }
    public long BytesUploaded { get; set; }

    /// <summary>The detail list was capped or dropped under back-pressure; counters stay exact.</summary>
    public bool ItemsTruncated { get; set; }

    /// <summary>
    /// False for transports that report no individual changes (native rsync): the run then
    /// has a status but no detail list, which is not the same as "nothing changed".
    /// </summary>
    public bool HasItemDetails { get; set; } = true;

    public int TotalChanges => CreatedToLocal + CreatedToRemote + ChangedToLocal + ChangedToRemote
                               + DeletedLocal + DeletedRemote + MovedGuessed;
}

/// <summary>
/// One recorded change of a run. Paths are share-relative with forward slashes. A folder
/// created, deleted or moved as a unit is one row (<see cref="ChildCount"/> when known).
/// </summary>
public sealed class SyncRunItem
{
    public long Id { get; set; }
    public Guid RunId { get; set; }

    /// <summary>Denormalized so the history of one path across runs needs no join.</summary>
    public Guid SyncDefinitionId { get; set; }

    public string Path { get; set; } = string.Empty;
    public string? OldPath { get; set; }
    public bool IsDirectory { get; set; }
    public int? ChildCount { get; set; }
    public SyncRunAction Action { get; set; }

    /// <summary>Null for failures that are not tied to one endpoint (e.g. a listing).</summary>
    public SyncRunDirection? Direction { get; set; }

    public long? SizeBefore { get; set; }
    public long? SizeAfter { get; set; }
    public DateTime? ModifiedBeforeUtc { get; set; }
    public DateTime? ModifiedAfterUtc { get; set; }
    public SyncMoveConfidence? MoveConfidence { get; set; }
    public SyncFailureOperation? FailureOperation { get; set; }

    /// <summary>Short failure reason (provider message, capped; never credentials).</summary>
    public string? Reason { get; set; }
}
