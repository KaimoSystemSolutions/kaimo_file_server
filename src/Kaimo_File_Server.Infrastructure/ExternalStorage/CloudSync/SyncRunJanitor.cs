using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;
using Kaimo_File_Server.Infrastructure.Configuration;
using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;

/// <summary>
/// Retention of the sync history: change details expire first (they are the bulk), the run
/// summaries much later. Deletes in batches by primary key so one pass never holds a long
/// lock. A retention of 0 days or less keeps that part forever. Also closes runs left
/// "running" by a process that ended before writing their final status.
/// </summary>
public sealed class SyncRunJanitor(
    ISyncRunRepository runs,
    IConfigRepository config,
    TimeProvider time,
    ILogger<SyncRunJanitor> logger,
    int batchSize = 5_000)
{
    public const string ItemRetentionDaysConfigKey = "sync.history.itemRetentionDays";
    public const string RunRetentionDaysConfigKey = "sync.history.runRetentionDays";
    public const int DefaultItemRetentionDays = 90;
    public const int DefaultRunRetentionDays = 365;

    /// <summary>Upper bound of both retentions (about 100 years); larger values are treated as this.</summary>
    public const int MaxRetentionDays = 36_500;

    // No run outlives its operation lease; the margin covers clock skew and the final write.
    private static readonly TimeSpan StaleRunAge =
        DatabaseCloudSyncOperationCoordinator.LeaseLifetimeCap + TimeSpan.FromHours(1);

    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        DateTime now = time.GetUtcNow().UtcDateTime;
        int stale = await runs.MarkStaleRunsInterruptedAsync(now - StaleRunAge, cancellationToken);
        if (stale > 0)
            logger.LogInformation("Sync history cleanup marked {Runs} abandoned runs as interrupted.", stale);

        int itemDays = Math.Min(await config.GetAsync(ItemRetentionDaysConfigKey, DefaultItemRetentionDays), MaxRetentionDays);
        int runDays = Math.Min(await config.GetAsync(RunRetentionDaysConfigKey, DefaultRunRetentionDays), MaxRetentionDays);

        int items = itemDays > 0
            ? await DeleteAllAsync(cutoff => runs.DeleteItemsBeforeAsync(cutoff, batchSize, cancellationToken), now.AddDays(-itemDays))
            : 0;
        int expiredRuns = runDays > 0
            ? await DeleteAllAsync(cutoff => runs.DeleteRunsBeforeAsync(cutoff, batchSize, cancellationToken), now.AddDays(-runDays))
            : 0;
        if (items + expiredRuns > 0)
            logger.LogInformation(LogEvents.SyncHistoryPruned, LogMessages.SyncHistoryPruned, items, expiredRuns);
    }

    private async Task<int> DeleteAllAsync(Func<DateTime, Task<int>> deleteBatch, DateTime cutoff)
    {
        int total = 0;
        int deleted;
        do
        {
            deleted = await deleteBatch(cutoff);
            total += deleted;
        } while (deleted >= batchSize);
        return total;
    }
}
