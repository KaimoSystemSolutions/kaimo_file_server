using Kaimo_File_Server.Core.Security.Demo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;

/// <summary>
/// Runs <see cref="SyncRunJanitor"/> every few hours. Registered in the Web host only (single
/// owner), next to the recycle-bin janitor; does nothing in the read-only demo.
/// </summary>
public sealed class SyncRunJanitorService(
    IServiceScopeFactory scopeFactory,
    DemoModeOptions demoMode,
    ILogger<SyncRunJanitorService> logger) : BackgroundService
{
    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (demoMode.ReadOnly)
            return;

        try
        {
            await Task.Delay(StartDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<SyncRunJanitor>().RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Sync history cleanup failed");
                }
                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
