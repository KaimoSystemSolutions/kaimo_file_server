using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Core.Security.Demo;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Infrastructure.Time;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Infrastructure.Auditing;

/// <summary>
/// Deletes audit entries older than the configured number of days, in batches: every night at 03:00
/// server time, and shortly after the start for a server that is switched off at night. Registered
/// in the Web host only (single owner); does nothing in the read-only demo.
/// </summary>
public sealed class AuditRetentionService(
    AuditLogStore store,
    IServiceScopeFactory scopeFactory,
    DemoModeOptions demo,
    TimeProvider time,
    ILogger<AuditRetentionService> logger,
    int batchSize = 5_000) : BackgroundService
{
    public const string ConfigKey = "audit.retentionDays";
    public const int DefaultDays = 365;

    /// <summary>Upper bound of the retention (about 100 years); larger stored values are treated as this.</summary>
    public const int MaxDays = 36_500;

    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(10);
    private static readonly TimeOnly RunAt = new(3, 0);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (demo.ReadOnly)
            return;

        try
        {
            await Task.Delay(StartDelay, stoppingToken);
            while (true)
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(LogEvents.AuditRetentionFailed, ex, LogMessages.AuditRetentionFailed);
                }
                var now = time.GetUtcNow().UtcDateTime;
                await Task.Delay(NextRunUtc(now, time.LocalTimeZone) - now, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>The next 03:00 in <paramref name="zone"/> after <paramref name="nowUtc"/>.</summary>
    public static DateTime NextRunUtc(DateTime nowUtc, TimeZoneInfo zone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone));
        var run = WallClock.ToUtc(today.ToDateTime(RunAt), zone);
        return run > nowUtc ? run : WallClock.ToUtc(today.AddDays(1).ToDateTime(RunAt), zone);
    }

    /// <summary>Applies the retention once; 0 days or less keeps everything.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var config = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var days = Math.Min(await config.GetFreshAsync(ConfigKey, DefaultDays), MaxDays);
        if (days <= 0)
            return;

        var cutoff = time.GetUtcNow().UtcDateTime.AddDays(-days);
        int total = 0, deleted;
        do
        {
            deleted = await store.DeleteBeforeAsync(cutoff, batchSize, ct);
            total += deleted;
        } while (deleted >= batchSize);

        if (total > 0)
            logger.LogInformation(LogEvents.AuditLogPruned, LogMessages.AuditLogPruned, total, days);
    }
}
