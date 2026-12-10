using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Services;
using Kaimo_File_Server.Core.Storage;
using Kaimo_File_Server.Infrastructure.Services.Pools;
using Kaimo_File_Server.Web.Components.Pages.Settings.Components;
using Kaimo_File_Server.Web.Components.Shared;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Pages;

/// <summary>
/// Each pool card in the Storage tab shows whether Kaimo still accepts writes there. The level
/// comes from the storage monitor (the same probe the write block uses), so badge and block
/// agree; without a monitor result the shown figures are classified instead.
/// </summary>
public sealed class StorageSettingsSpaceBadgeTests
{
    private const long GiB = 1024L * 1024 * 1024;

    private static StorageUsageInfo Pool(long free)
        => new("/data/storage/pool01", "/data/storage/pool01", 1000 * GiB, 1000 * GiB - free, free, Available: true);

    [Fact]
    public void Level_ComesFromTheMonitor_WhenItKnowsThePool()
    {
        IReadOnlyList<StorageVolumeState> volumes =
        [
            new(new StorageVolume("pool01", "/data/storage/pool01", false),
                new DiskSpaceStatus(DiskSpaceLevel.Critical, 40 * GiB, 1000 * GiB)),
        ];

        // The card's figures (root-reserved blocks included) would still say "low".
        Assert.Equal(DiskSpaceLevel.Critical, StorageSettings.SpaceLevel(volumes, Pool(60 * GiB)));
    }

    [Theory]
    [InlineData(500, DiskSpaceLevel.Ok)]
    [InlineData(100, DiskSpaceLevel.Low)]
    [InlineData(10, DiskSpaceLevel.Critical)]
    public void Level_IsClassifiedFromTheFigures_WithoutAMonitorResult(long freeGiB, DiskSpaceLevel expected)
        => Assert.Equal(expected, StorageSettings.SpaceLevel(null, Pool(freeGiB * GiB)));

    [Theory]
    [InlineData(DiskSpaceLevel.Ok, StatusTone.Positive)]
    [InlineData(DiskSpaceLevel.Low, StatusTone.Warning)]
    [InlineData(DiskSpaceLevel.Critical, StatusTone.Negative)]
    public void Tone_MatchesTheLevel(DiskSpaceLevel level, StatusTone tone)
        => Assert.Equal(tone, StorageSettings.LevelTone(level));

    [Fact]
    public void Label_IsLocalized()
    {
        Assert.Equal(Resources.Web_Storage_Level_Ok, StorageSettings.LevelLabel(DiskSpaceLevel.Ok));
        Assert.Equal(Resources.Web_Storage_Level_Low, StorageSettings.LevelLabel(DiskSpaceLevel.Low));
        Assert.Equal(Resources.Web_Storage_Level_Critical, StorageSettings.LevelLabel(DiskSpaceLevel.Critical));
    }
}
