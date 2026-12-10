using Kaimo_File_Server.Core.Services.Notifications;
using Kaimo_File_Server.Core.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Infrastructure.Services.Pools;

/// <summary>
/// Watches the fill level of every pool and of the system data every few minutes. A rise to
/// "low" or "critical" (writes blocked by <see cref="DiskSpaceGuard"/>) publishes one
/// <see cref="NotificationEventCatalog.StorageLowSpace"/> event; the same level is not mailed
/// again until the volume recovered. <see cref="Volumes"/> feeds the admin banner.
/// Registered in the Web host only (single owner, like the recycle-bin janitor).
/// ponytail: the levels live in memory, so a restart while a volume is low mails once more;
/// the rule's throttle (one day per volume and level) absorbs that.
/// </summary>
public sealed class StorageSpaceMonitor(
    DiskSpaceGuard guard,
    INotificationPublisher notifications,
    IReadOnlyList<StorageVolume> volumes,
    ILogger<StorageSpaceMonitor> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    private readonly Dictionary<string, DiskSpaceLevel> _lastLevel = new(StringComparer.Ordinal);
    private IReadOnlyList<StorageVolumeState> _volumes = [];

    /// <summary>The volumes of the last run that could be read.</summary>
    public IReadOnlyList<StorageVolumeState> Volumes => _volumes;

    /// <summary>Raised after a run in which any level changed.</summary>
    public event Action? Changed;

    /// <summary>
    /// The pools plus the system data, which is left out when it lives on a pool's device
    /// (one disk, one warning). Unknown devices (no mountinfo) are kept.
    /// </summary>
    public static IReadOnlyList<StorageVolume> VolumesFor(
        IEnumerable<string> poolPaths, string applicationDataPath, IReadOnlyDictionary<string, string> mounts)
    {
        var result = poolPaths
            .Select(p => new StorageVolume(Path.GetFileName(Path.TrimEndingDirectorySeparator(p)), p, IsSystemData: false))
            .ToList();

        var systemDevice = SystemInfoService.ResolveDeviceId(applicationDataPath, mounts);
        var shared = systemDevice is not null
            && result.Any(v => SystemInfoService.ResolveDeviceId(v.Path, mounts) == systemDevice);
        if (!shared)
            result.Add(new StorageVolume(applicationDataPath, applicationDataPath, IsSystemData: true));
        return result;
    }

    /// <summary>Device ids of the current mounts (empty off Linux), for <see cref="VolumesFor"/>.</summary>
    public static IReadOnlyDictionary<string, string> ReadMounts() => SystemInfoService.ReadMountInfo();

    public async Task RunOnceAsync(CancellationToken ct)
    {
        var states = new List<StorageVolumeState>(volumes.Count);
        var changed = false;

        foreach (var volume in volumes)
        {
            ct.ThrowIfCancellationRequested();
            DiskSpaceStatus status;
            try
            {
                status = guard.GetLevel(volume.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                logger.LogWarning(ex, "Free space of {Volume} could not be read", volume.Path);
                continue;
            }

            states.Add(new StorageVolumeState(volume, status));
            var previous = _lastLevel.GetValueOrDefault(volume.Path, DiskSpaceLevel.Ok);
            if (_lastLevel.TryGetValue(volume.Path, out var known) && known == status.Level)
                continue;

            changed = true;
            _lastLevel[volume.Path] = status.Level;
            if (status.Level > previous)
                await PublishAsync(volume, status, ct);
        }

        _volumes = states;
        if (changed)
            Changed?.Invoke();
    }

    private async Task PublishAsync(StorageVolume volume, DiskSpaceStatus status, CancellationToken ct)
    {
        logger.LogWarning("Storage {Volume} is {Level}: {Free} of {Total} bytes free",
            volume.Path, status.Level, status.FreeBytes, status.TotalBytes);
        try
        {
            await notifications.PublishAsync(NotificationEvents.StorageLowSpace(
                volume.Name, volume.Path, status.Level == DiskSpaceLevel.Critical, status.FreeBytes, status.TotalBytes,
                volume.IsSystemData), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The banner still shows it; a failed outbox insert must not stop the monitor.
            logger.LogError(ex, "Storage warning for {Volume} could not be queued", volume.Path);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Storage space check failed");
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct); }
        catch (OperationCanceledException) { return false; }
    }
}
