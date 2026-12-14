using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;

namespace Kaimo_File_Server.Core.Tests.Services.Sync;

/// <summary>
/// In-memory <see cref="ISyncRunRepository"/> for recorder tests. Writes can be held back
/// (<see cref="ItemGate"/>) to simulate a slow database, or fail (<see cref="FailItems"/>).
/// </summary>
internal sealed class InMemorySyncRunStore : ISyncRunRepository
{
    private long _nextId;
    private readonly object _gate = new();

    public List<SyncRun> StartedRuns { get; } = [];
    public List<SyncRun> CompletedRuns { get; } = [];
    public List<SyncRunItem> Items { get; } = [];

    /// <summary>When set, every item insert waits for it (slow database).</summary>
    public TaskCompletionSource? ItemGate { get; set; }

    public bool FailItems { get; set; }
    public bool FailStart { get; set; }

    /// <summary>Path column length; an insert with a longer path fails as a whole.</summary>
    public int MaxPathLength { get; set; } = int.MaxValue;

    public Task InsertRunAsync(SyncRun run, CancellationToken cancellationToken = default)
    {
        if (FailStart)
            throw new InvalidOperationException("database down");
        lock (_gate)
            StartedRuns.Add(Copy(run));
        return Task.CompletedTask;
    }

    public async Task InsertItemsAsync(IReadOnlyList<SyncRunItem> items, CancellationToken cancellationToken = default)
    {
        if (ItemGate is { } gate)
            await gate.Task;
        if (FailItems)
            throw new InvalidOperationException("database down");
        // Like the varchar column: one overlong row fails the whole insert.
        if (items.Any(item => item.Path.Length > MaxPathLength || item.OldPath?.Length > MaxPathLength))
            throw new InvalidOperationException("value too long for type character varying");
        lock (_gate)
            foreach (var item in items)
            {
                item.Id = ++_nextId;
                Items.Add(item);
            }
    }

    public Task ReplaceItemsAsync(IReadOnlyCollection<long> removeIds, IReadOnlyList<SyncRunItem> add,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Items.RemoveAll(item => removeIds.Contains(item.Id));
            foreach (var item in add)
            {
                item.Id = ++_nextId;
                Items.Add(item);
            }
        }
        return Task.CompletedTask;
    }

    public Task CompleteRunAsync(SyncRun run, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            CompletedRuns.Add(Copy(run));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SyncRun>> ListRunsAsync(Guid syncDefinitionId, int take, bool onlyWithChanges = false, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<SyncRun?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<SyncRunItem>> GetItemsAsync(Guid runId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<SyncPathHistoryEntry>> GetPathHistoryAsync(Guid syncDefinitionId, string path, int take,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<SyncRun>> ListDeletedSyncsAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<int> DeleteItemsBeforeAsync(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<int> DeleteRunsBeforeAsync(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<int> MarkStaleRunsInterruptedAsync(DateTime startedBeforeUtc, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    private static SyncRun Copy(SyncRun run) => (SyncRun)typeof(SyncRun)
        .GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .Invoke(run, null)!;
}
