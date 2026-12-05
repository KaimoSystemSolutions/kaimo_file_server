using Kaimo_File_Server.Infrastructure.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Infrastructure.Time;

/// <summary>
/// Loads the server time zone into <see cref="ServerTimeProvider"/> and polls it, so a
/// change saved in the Web UI reaches the Host and the other processes within one poll
/// interval. The first load runs in <see cref="StartAsync"/>, before the hosted services
/// registered after it (the schedulers) start, so no schedule is evaluated in UTC by accident.
/// </summary>
public sealed class ServerTimeZoneReloader(
    ServerTimeProvider provider,
    IServiceScopeFactory scopeFactory,
    ILogger<ServerTimeZoneReloader> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);
    private string? _lastApplied;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        var tz = Environment.GetEnvironmentVariable("TZ");
        if (IsIgnoredLegacyTz(tz))
            logger.LogWarning(
                "The TZ environment variable ({Tz}) has no effect anymore: all services run in UTC. " +
                "Select the server time zone under Settings instead and remove TZ from docker-compose/.env.", tz);

        await ApplyOnceAsync();
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            await ApplyOnceAsync();
        }
    }

    /// <summary>Reads the stored zone (bypassing the cache) and applies it. Never throws.</summary>
    public async Task ApplyOnceAsync()
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var config = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
            var id = await config.GetFreshAsync(ServerTimeProvider.ConfigKey, ServerTimeProvider.DefaultZoneId);
            provider.Apply(id);

            if (string.Equals(id, _lastApplied, StringComparison.Ordinal))
                return;
            _lastApplied = id;
            if (provider.LocalTimeZone == TimeZoneInfo.Utc && !string.IsNullOrWhiteSpace(id) && !ServerTimeProvider.IsUtcAlias(id))
                logger.LogWarning("Unknown server time zone '{Zone}'; using UTC.", id);
            else
                logger.LogInformation("Server time zone: {Zone}", provider.LocalTimeZone.Id);
        }
        catch (Exception ex)
        {
            // Keep the last known zone; the next poll retries.
            logger.LogWarning(ex, "Could not load the server time zone.");
        }
    }

    /// <summary>A leftover TZ variable that names a zone other than UTC (it is ignored now).</summary>
    public static bool IsIgnoredLegacyTz(string? tz)
        => !string.IsNullOrWhiteSpace(tz) && !ServerTimeProvider.IsUtcAlias(tz);
}
