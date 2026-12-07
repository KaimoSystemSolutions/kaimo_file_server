using Kaimo_File_Server.Core.Domain;
using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Core.Services.CloudSync;

// The single background writer: runs beside the sync and after it, never inside it.
public sealed partial class SyncRunRecorder
{
    private const int BatchSize = 1_000;
    private static readonly TimeSpan CoalesceDelay = TimeSpan.FromMilliseconds(100);
    private const int MaxReasonLength = 500;
    private const int MaxErrorCodeLength = 200;

    private async Task WriteAsync()
    {
        try
        {
            bool healthy = await TryStoreAsync(() => _store.InsertRunAsync(_run), "insert the run");
            var batch = new List<SyncRunItem>(BatchSize);
            // Rows a move may pair; only rows that reached the database (they carry their id).
            var moveCandidates = new List<SyncRunItem>();
            var reader = _channel.Reader;
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (batch.Count < BatchSize && reader.TryRead(out var item))
                    batch.Add(item);
                bool full = batch.Count == BatchSize;
                healthy = await FlushAsync(batch, healthy, moveCandidates);
                // Waking up for every row would cost the sync a thread-pool hop per change
                // (measured: ~7 % of an in-memory run). Let rows collect for a moment instead;
                // the channel holds far more than a sync produces in that time.
                if (!full && Volatile.Read(ref _completed) == 0)
                    await Task.Delay(CoalesceDelay).ConfigureAwait(false);
            }

            batch.AddRange(FailureItems());
            healthy = await FlushAsync(batch, healthy, moveCandidates);

            CopyCountersToRun();
            if (healthy)
                await PairMovesAsync(moveCandidates);
            await TryStoreAsync(() => _store.CompleteRunAsync(_run), "complete the run");
        }
        catch (Exception exception)
        {
            // A history failure must never surface in the sync.
            _logger?.LogWarning(exception, "Sync run history: writing run {RunId} failed.", _run.Id);
        }
    }

    private async Task<bool> FlushAsync(List<SyncRunItem> batch, bool healthy, List<SyncRunItem> moveCandidates)
    {
        if (batch.Count == 0)
            return healthy;
        SyncRunItem[] rows = batch.ToArray();
        batch.Clear();
        if (healthy && await TryStoreAsync(() => _store.InsertItemsAsync(rows), "insert change rows"))
        {
            moveCandidates.AddRange(rows.Where(row => row.Action is SyncRunAction.Created or SyncRunAction.Deleted));
            return true;
        }

        // After the first failure the rest is dropped: no retries pile up behind a broken database.
        Volatile.Write(ref _truncated, 1);
        return false;
    }

    private IEnumerable<SyncRunItem> FailureItems()
    {
        foreach (var failure in _failures)
        {
            if (Relative(failure.LocalPath ?? failure.Path) is not { } relative)
                continue;
            if (!TryReserve())
                yield break;
            yield return new SyncRunItem
            {
                RunId = _run.Id,
                SyncDefinitionId = _run.SyncDefinitionId,
                Path = relative,
                Action = SyncRunAction.Failed,
                Direction = failure.Operation switch
                {
                    SyncFailureOperation.Upload => SyncRunDirection.ToRemote,
                    SyncFailureOperation.Download => SyncRunDirection.ToLocal,
                    _ => null
                },
                FailureOperation = failure.Operation,
                Reason = Truncate(failure.Reason, MaxReasonLength)
            };
        }
    }

    private void CopyCountersToRun()
    {
        _run.Status = _status;
        _run.ErrorCode = _errorCode is null ? null : Truncate(_errorCode, MaxErrorCodeLength);
        _run.FinishedAtUtc = DateTime.UtcNow;
        _run.CreatedToLocal = Volatile.Read(ref _counts[0]);
        _run.CreatedToRemote = Volatile.Read(ref _counts[1]);
        _run.ChangedToLocal = Volatile.Read(ref _counts[2]);
        _run.ChangedToRemote = Volatile.Read(ref _counts[3]);
        _run.DeletedLocal = Volatile.Read(ref _counts[4]);
        _run.DeletedRemote = Volatile.Read(ref _counts[5]);
        _run.FailureCount = _failures.Length;
        _run.BytesDownloaded = Interlocked.Read(ref _bytesDownloaded);
        _run.BytesUploaded = Interlocked.Read(ref _bytesUploaded);
        _run.ItemsTruncated = Volatile.Read(ref _truncated) != 0;
    }

    private async Task<bool> TryStoreAsync(Func<Task> write, string step)
    {
        try
        {
            await write().ConfigureAwait(false);
            return true;
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception,
                "Sync run history: could not {Step} for run {RunId}; the sync itself is unaffected.",
                step, _run.Id);
            return false;
        }
    }

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];
}
