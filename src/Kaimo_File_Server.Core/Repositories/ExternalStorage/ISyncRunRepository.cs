using Kaimo_File_Server.Core.Domain;

namespace Kaimo_File_Server.Core.Repositories.ExternalStorage;

/// <summary>
/// Change history of sync runs (<c>sync_runs</c> / <c>sync_run_items</c>). Rows are kept after
/// the sync itself is deleted; retention is time-based (see the sync run janitor).
/// </summary>
public interface ISyncRunRepository
{
    /// <summary>Inserts the row of a run that has just started.</summary>
    Task InsertRunAsync(SyncRun run, CancellationToken cancellationToken = default);

    /// <summary>Appends detail rows; their <see cref="SyncRunItem.Id"/> is set on return.</summary>
    Task InsertItemsAsync(IReadOnlyList<SyncRunItem> items, CancellationToken cancellationToken = default);

    /// <summary>Removes the given detail rows and inserts others in one save (move pairing).</summary>
    Task ReplaceItemsAsync(
        IReadOnlyCollection<long> removeIds,
        IReadOnlyList<SyncRunItem> add,
        CancellationToken cancellationToken = default);

    /// <summary>Writes the final status and counters; inserts the row if the start insert was lost.</summary>
    Task CompleteRunAsync(SyncRun run, CancellationToken cancellationToken = default);

    /// <summary>Newest first, runs and the deletion row of one sync definition.</summary>
    /// <param name="onlyWithChanges">
    /// Leaves out successful runs that changed nothing. Runs without details (native rsync) stay:
    /// nobody knows whether they changed something.
    /// </param>
    Task<IReadOnlyList<SyncRun>> ListRunsAsync(
        Guid syncDefinitionId, int take, bool onlyWithChanges = false, CancellationToken cancellationToken = default);

    Task<SyncRun?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SyncRunItem>> GetItemsAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>The latest recorded changes of one path (current or former) across runs, newest first.</summary>
    Task<IReadOnlyList<SyncPathHistoryEntry>> GetPathHistoryAsync(
        Guid syncDefinitionId, string path, int take, CancellationToken cancellationToken = default);

    /// <summary>Deletion rows of syncs that no longer exist, newest first.</summary>
    Task<IReadOnlyList<SyncRun>> ListDeletedSyncsAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes up to <paramref name="batchSize"/> detail rows of runs started before the cutoff.</summary>
    Task<int> DeleteItemsBeforeAsync(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default);

    /// <summary>Deletes up to <paramref name="batchSize"/> run rows (with their details) started before the cutoff.</summary>
    Task<int> DeleteRunsBeforeAsync(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks runs still "running" that started before the cutoff as interrupted: their process
    /// ended before the final status was written. The finish time stays unknown (null).
    /// </summary>
    Task<int> MarkStaleRunsInterruptedAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default);
}

/// <summary>One change of a path in an earlier run.</summary>
public sealed record SyncPathHistoryEntry(Guid RunId, DateTime StartedAtUtc, SyncRunItem Item);
