using System.Globalization;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Storage;
using Kaimo_File_Server.Infrastructure.Services.Pools;
using Kaimo_File_Server.Web.Components.Layout;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Layout;

/// <summary>The admin banner names the volume, the free space and what "critical" means.</summary>
public sealed class StorageSpaceBannerTests
{
    private const long GiB = 1024L * 1024 * 1024;

    private static StorageVolumeState State(string name, bool system, DiskSpaceLevel level, long free)
        => new(new StorageVolume(name, "/data/" + name, system), new DiskSpaceStatus(level, free, 1000 * GiB));

    [Fact]
    public void Low_NamesThePoolAndTheFreeShare()
    {
        var text = StorageSpaceBanner.Message(State("pool01", false, DiskSpaceLevel.Low, 100 * GiB));

        Assert.Equal(string.Format(CultureInfo.CurrentCulture, Resources.Web_StorageAlert_Low, "pool01", "100 GB", 10), text);
    }

    [Fact]
    public void Critical_UsesTheBlockedWording()
        => Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, Resources.Web_StorageAlert_Critical, "pool01", "10 GB"),
            StorageSpaceBanner.Message(State("pool01", false, DiskSpaceLevel.Critical, 10 * GiB)));

    [Fact]
    public void CriticalSystemData_DoesNotClaimThatFilesAreRefused()
    {
        // Only pool writes are blocked; system data on its own disk blocks nothing.
        var text = StorageSpaceBanner.Message(State("kaimo-system", true, DiskSpaceLevel.Critical, 1 * GiB));

        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, Resources.Web_StorageAlert_CriticalSystemData, "1 GB"),
            text);
    }

    [Fact]
    public void SystemData_IsNamedAsSuch()
        => Assert.Contains(Resources.Web_StorageAlert_SystemData,
            StorageSpaceBanner.Message(State("kaimo-system", true, DiskSpaceLevel.Low, 100 * GiB)));

    [Fact]
    public void OnlyNonOkVolumes_AreShown_AndOnlyToAdmins()
    {
        IReadOnlyList<StorageVolumeState> volumes =
        [
            State("pool01", false, DiskSpaceLevel.Ok, 500 * GiB),
            State("pool02", false, DiskSpaceLevel.Critical, 10 * GiB),
        ];

        Assert.Equal(["pool02"], StorageSpaceBanner.Alerts(volumes, visible: true).Select(s => s.Volume.Name));
        Assert.Empty(StorageSpaceBanner.Alerts(volumes, visible: false));
    }
}
