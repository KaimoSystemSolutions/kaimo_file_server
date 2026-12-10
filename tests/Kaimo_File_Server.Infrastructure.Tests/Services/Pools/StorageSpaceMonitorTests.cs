using System.Text.Json;
using Kaimo_File_Server.Core.Domain.Notifications;
using Kaimo_File_Server.Core.Services.Notifications;
using Kaimo_File_Server.Core.Storage;
using Kaimo_File_Server.Infrastructure.Services.Pools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Services.Pools;

/// <summary>
/// The storage monitor warns administrators once per volume and level (mail + UI state) when a
/// pool or the system data runs full, and again only after the level went back and rose anew.
/// </summary>
public sealed class StorageSpaceMonitorTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private const long Total = 1000 * GiB;

    private readonly Dictionary<string, long> _free = new() { ["/data/storage/pool01"] = 500 * GiB };
    private readonly List<NotificationEvent> _published = [];

    private sealed class Publisher(List<NotificationEvent> sink) : INotificationPublisher
    {
        public Task PublishAsync(NotificationEvent notification, CancellationToken ct = default)
        {
            sink.Add(notification);
            return Task.CompletedTask;
        }
    }

    private StorageSpaceMonitor Monitor(params StorageVolume[] volumes)
        => new(new DiskSpaceGuard(path => _free.TryGetValue(path, out var f) ? (f, Total) : throw new IOException("gone")),
            new Publisher(_published),
            volumes.Length > 0 ? volumes : [new StorageVolume("pool01", "/data/storage/pool01", IsSystemData: false)],
            NullLogger<StorageSpaceMonitor>.Instance);

    private static Dictionary<string, string> Payload(NotificationEvent e)
        => JsonSerializer.Deserialize<Dictionary<string, string>>(e.PayloadJson)!;

    [Fact]
    public async Task Ok_PublishesNothing_AndReportsTheLevel()
    {
        var monitor = Monitor();

        await monitor.RunOnceAsync(CancellationToken.None);

        Assert.Empty(_published);
        Assert.Equal(DiskSpaceLevel.Ok, Assert.Single(monitor.Volumes).Status.Level);
    }

    [Fact]
    public async Task Low_PublishesOnce_ForTheSameLevel()
    {
        var monitor = Monitor();
        _free["/data/storage/pool01"] = 100 * GiB;

        await monitor.RunOnceAsync(CancellationToken.None);
        await monitor.RunOnceAsync(CancellationToken.None);

        var e = Assert.Single(_published);
        Assert.Equal(NotificationEventCatalog.StorageLowSpace, e.Type);
        Assert.Equal("low", Payload(e)["level"]);
        Assert.Equal("pool01", Payload(e)["volume.name"]);
        Assert.Equal("10", Payload(e)["freePercent"]);
    }

    [Fact]
    public async Task RisingToCritical_PublishesAgain()
    {
        var monitor = Monitor();
        _free["/data/storage/pool01"] = 100 * GiB;
        await monitor.RunOnceAsync(CancellationToken.None);

        _free["/data/storage/pool01"] = 10 * GiB;
        await monitor.RunOnceAsync(CancellationToken.None);

        Assert.Equal(["low", "critical"], _published.Select(e => Payload(e)["level"]));
    }

    [Fact]
    public async Task Recovery_RearmsTheWarning()
    {
        var monitor = Monitor();
        _free["/data/storage/pool01"] = 100 * GiB;
        await monitor.RunOnceAsync(CancellationToken.None);
        _free["/data/storage/pool01"] = 500 * GiB;
        await monitor.RunOnceAsync(CancellationToken.None);
        _free["/data/storage/pool01"] = 100 * GiB;
        await monitor.RunOnceAsync(CancellationToken.None);

        Assert.Equal(2, _published.Count);
    }

    [Fact]
    public async Task FallingFromCriticalToLow_DoesNotMail()
    {
        var monitor = Monitor();
        _free["/data/storage/pool01"] = 10 * GiB;
        await monitor.RunOnceAsync(CancellationToken.None);
        _free["/data/storage/pool01"] = 100 * GiB;
        await monitor.RunOnceAsync(CancellationToken.None);

        Assert.Single(_published);
        Assert.Equal(DiskSpaceLevel.Low, Assert.Single(monitor.Volumes).Status.Level);
    }

    [Fact]
    public async Task UnreadableVolume_IsSkipped_OthersAreStillChecked()
    {
        _free["/data/storage/pool02"] = 10 * GiB;
        var monitor = Monitor(
            new StorageVolume("missing", "/nowhere", false),
            new StorageVolume("pool02", "/data/storage/pool02", false));

        await monitor.RunOnceAsync(CancellationToken.None);

        Assert.Equal("pool02", Payload(Assert.Single(_published))["volume.name"]);
        Assert.Equal("pool02", Assert.Single(monitor.Volumes).Volume.Name);
    }

    [Fact]
    public async Task Changed_IsRaised_WhenALevelChanges()
    {
        var monitor = Monitor();
        var raised = 0;
        monitor.Changed += () => raised++;

        await monitor.RunOnceAsync(CancellationToken.None);
        _free["/data/storage/pool01"] = 100 * GiB;
        await monitor.RunOnceAsync(CancellationToken.None);
        await monitor.RunOnceAsync(CancellationToken.None);

        Assert.Equal(2, raised); // first result, then ok -> low
    }

    [Theory]
    [InlineData("en", false, "no longer accepts new files")]
    [InlineData("de", false, "nimmt keine neuen Dateien mehr an")]
    [InlineData("en", true, "Files in the storage pools are not affected")]
    [InlineData("de", true, "Dateien in den Speicherpools sind nicht betroffen")]
    public async Task CriticalMail_ClaimsTheWriteBlock_OnlyForPools(string language, bool systemData, string expected)
    {
        // Only pool writes are blocked: full system data on its own disk endangers the
        // database and sign-in, but Kaimo still accepts files.
        var path = systemData ? "/data/kaimo-system" : "/data/storage/pool01";
        _free[path] = 10 * GiB;
        await Monitor(new StorageVolume(systemData ? path : "pool01", path, systemData)).RunOnceAsync(CancellationToken.None);
        var payload = Payload(Assert.Single(_published));

        var mail = await new Kaimo_File_Server.Infrastructure.Notifications.MailTemplateRenderer().RenderAsync(
            Kaimo_File_Server.Infrastructure.Notifications.DefaultMailTemplates.Get(NotificationEventCatalog.StorageLowSpace, language),
            Kaimo_File_Server.Infrastructure.Notifications.MailLayoutSettings.Default(),
            payload, language, null);

        Assert.Equal(systemData ? "true" : "false", payload["volume.system"]);
        Assert.Contains(expected, mail.Html);
    }

    [Fact]
    public void VolumesFor_SkipsSystemData_OnAPoolDevice()
    {
        var mounts = new Dictionary<string, string>
        {
            ["/"] = "0:1",
            ["/data/storage/pool01"] = "8:1",
            ["/data/kaimo-system"] = "8:1",
        };

        var volumes = StorageSpaceMonitor.VolumesFor(["/data/storage/pool01"], "/data/kaimo-system", mounts);

        Assert.Equal(["pool01"], volumes.Select(v => v.Name));
    }

    [Fact]
    public void VolumesFor_KeepsSystemData_OnItsOwnDevice()
    {
        var mounts = new Dictionary<string, string>
        {
            ["/"] = "0:1",
            ["/data/storage/pool01"] = "8:1",
            ["/data/kaimo-system"] = "8:2",
        };

        var volumes = StorageSpaceMonitor.VolumesFor(["/data/storage/pool01"], "/data/kaimo-system", mounts);

        Assert.Equal(2, volumes.Count);
        Assert.True(volumes[1].IsSystemData);
    }

    [Fact]
    public void VolumesFor_KeepsSystemData_WhenDevicesAreUnknown()
        => Assert.Equal(2, StorageSpaceMonitor.VolumesFor(
            ["/data/storage/pool01"], "/data/kaimo-system", new Dictionary<string, string>()).Count);
}
