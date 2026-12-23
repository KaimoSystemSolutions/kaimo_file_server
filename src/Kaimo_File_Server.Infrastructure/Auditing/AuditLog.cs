using System.Threading.Channels;
using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Core.Security.Demo;
using Kaimo_File_Server.Core.Services.Auditing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Infrastructure.Auditing;

/// <summary>
/// The writer behind <see cref="IAuditLog"/>: callers only enqueue, one background loop stores the
/// entries in batches. A batch that could not be stored goes back into the queue and is retried.
/// Runs in every process; the read-only demo records nothing.
/// </summary>
public sealed class AuditLog(
    AuditLogStore store, DemoModeOptions demo, ILogger<AuditLog> logger, int capacity = 10_000) : BackgroundService, IAuditLog
{
    public const int BatchSize = 500;

    // The first entry is stored at once; the pause after it lets a burst collect into few commits.
    private static readonly TimeSpan PauseBetweenFlushes = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

    private readonly Channel<AuditEntry> _queue = Channel.CreateBounded<AuditEntry>(
        new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.Wait });
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private long _dropped;

    public void Record(AuditEntry entry)
    {
        if (!demo.ReadOnly)
            Enqueue(entry);
    }

    /// <summary>
    /// Stores everything recorded so far. The background loop does this by itself; call it only
    /// where the entry must be visible right afterwards.
    /// </summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        await _flushGate.WaitAsync(ct);
        try
        {
            var batch = new List<AuditEntry>();
            while (true)
            {
                while (batch.Count < BatchSize && _queue.Reader.TryRead(out var entry))
                    batch.Add(entry);
                if (batch.Count == 0)
                    break;
                try
                {
                    await store.SaveAsync(batch, ct);
                }
                catch
                {
                    // The place in the queue does not matter, the log is ordered by the time of the event.
                    batch.ForEach(Enqueue);
                    throw;
                }
                // The queue was empty when this batch was taken. What arrived since waits for the next
                // flush; chasing it would never end under a steady load and commit every few entries.
                if (batch.Count < BatchSize)
                    break;
                batch.Clear();
            }

            if (Interlocked.Exchange(ref _dropped, 0) is > 0 and var dropped)
                logger.LogError(LogEvents.AuditEntriesDropped, LogMessages.AuditEntriesDropped, dropped);
        }
        finally
        {
            _flushGate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync(stoppingToken))
            {
                try
                {
                    await FlushAsync(stoppingToken);
                    await Task.Delay(PauseBetweenFlushes, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(LogEvents.AuditWriteFailed, ex, LogMessages.AuditWriteFailed, _queue.Reader.Count);
                    await Task.Delay(RetryDelay, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        try
        {
            await FlushAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(LogEvents.AuditEntriesLost, ex, LogMessages.AuditEntriesLost, _queue.Reader.Count);
        }
    }

    // With FullMode.Wait, TryWrite reports a full queue instead of blocking.
    private void Enqueue(AuditEntry entry)
    {
        if (!_queue.Writer.TryWrite(entry))
            Interlocked.Increment(ref _dropped);
    }
}
