using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Storage;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Storage;

/// <summary>
/// The free-space reserve that keeps a full pool from taking Postgres, logins and SMB
/// authorization down with it: writes stop at the reserve, the level drives alerts.
/// </summary>
public sealed class DiskSpaceGuardTests
{
    private const long GiB = 1024L * 1024 * 1024;

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static DiskSpaceGuard Guard(long free, long total, TimeProvider? time = null)
        => new(_ => (free, total), time);

    [Fact]
    public void Reserve_IsTwoGiB_OnSmallDisks()
        => Assert.Equal(2 * GiB, DiskSpaceGuard.ReserveFor(10 * GiB));

    [Fact]
    public void Reserve_IsFivePercent_OnLargeDisks()
        => Assert.Equal(50 * GiB, DiskSpaceGuard.ReserveFor(1000 * GiB));

    [Theory]
    [InlineData(2_000)]
    [InlineData(20_000)]
    [InlineData(1_000_000)]
    public void Reserve_IsCappedAtFiftyGiB_OnMultiTerabyteDisks(long totalGiB)
        // The reserve protects Postgres, logs and the search index, whose needs do not grow
        // with the disk: 5 % of 20 TiB (1 TiB) would lock away far more than they ever use.
        => Assert.Equal(50 * GiB, DiskSpaceGuard.ReserveFor(totalGiB * GiB));

    [Theory]
    [InlineData(20_000, 151, DiskSpaceLevel.Ok)]       // above the 150 GiB warning cap
    [InlineData(20_000, 149, DiskSpaceLevel.Low)]      // warned, writes still work
    [InlineData(20_000, 51, DiskSpaceLevel.Low)]
    [InlineData(20_000, 50, DiskSpaceLevel.Critical)]  // capped reserve reached
    [InlineData(2_000, 151, DiskSpaceLevel.Ok)]        // 15 % would be 300 GiB
    [InlineData(2_000, 149, DiskSpaceLevel.Low)]
    public void Classify_MultiTerabyteDisk_UsesTheCappedThresholds(
        long totalGiB, long freeGiB, DiskSpaceLevel expected)
        => Assert.Equal(expected, DiskSpaceGuard.Classify(freeGiB * GiB, totalGiB * GiB));

    [Fact]
    public void EnsureRoomFor_MultiTerabyteDisk_AllowsWritesDownToTheCappedReserve()
        => Guard(60 * GiB, 20_000 * GiB).EnsureRoomFor("/pool", 9 * GiB);

    [Fact]
    public void EnsureRoomFor_MultiTerabyteDisk_ThrowsBelowTheCappedReserve()
        => Assert.Throws<InsufficientStorageException>(
            () => Guard(60 * GiB, 20_000 * GiB).EnsureRoomFor("/pool", 11 * GiB));

    [Theory]
    [InlineData(500, DiskSpaceLevel.Ok)]       // 50 %
    [InlineData(149, DiskSpaceLevel.Low)]      // below 15 %
    [InlineData(51, DiskSpaceLevel.Low)]       // just above the 50 GiB reserve
    [InlineData(50, DiskSpaceLevel.Critical)]  // reserve reached
    [InlineData(0, DiskSpaceLevel.Critical)]
    public void Classify_ByFreeShare(long freeGiB, DiskSpaceLevel expected)
        => Assert.Equal(expected, DiskSpaceGuard.Classify(freeGiB * GiB, 1000 * GiB));

    [Fact]
    public void Classify_SmallDisk_WarnsBeforeTheReserveIsReached()
        // 10 GiB disk: the 2 GiB reserve is 20 %, so "low" must start above it, not at 15 %.
        => Assert.Equal(DiskSpaceLevel.Low, DiskSpaceGuard.Classify(3 * GiB, 10 * GiB));

    [Fact]
    public void EnsureRoomFor_EnoughSpace_DoesNotThrow()
        => Guard(100 * GiB, 1000 * GiB).EnsureRoomFor("/pool", 10 * GiB);

    [Fact]
    public void EnsureRoomFor_WriteWouldEatIntoReserve_ThrowsDiskFull()
    {
        var ex = Assert.Throws<InsufficientStorageException>(
            () => Guard(60 * GiB, 1000 * GiB).EnsureRoomFor("/pool", 11 * GiB));

        // Every transport already maps disk-full IOExceptions (REST/WebDAV 507, sync no retry).
        Assert.True(StorageErrors.IsDiskFull(ex));
    }

    [Fact]
    public void EnsureRoomFor_UnknownSize_ThrowsOnceReserveIsReached()
        => Assert.Throws<InsufficientStorageException>(
            () => Guard(50 * GiB, 1000 * GiB).EnsureRoomFor("/pool", 0));

    [Fact]
    public void EnsureRoomFor_ProbeFails_LetsTheWriteThrough()
    {
        // Fail open: a broken statfs must not block every upload; the OS still reports ENOSPC.
        var guard = new DiskSpaceGuard(_ => throw new IOException("statfs failed"));
        guard.EnsureRoomFor("/pool", 1);
    }

    [Fact]
    public void EnsureRoomFor_CachesTheProbeBriefly()
    {
        var clock = new FakeClock();
        var probes = 0;
        var guard = new DiskSpaceGuard(_ => { probes++; return (500 * GiB, 1000 * GiB); }, clock);

        guard.EnsureRoomFor("/pool", 0);
        guard.EnsureRoomFor("/pool", 0);
        Assert.Equal(1, probes);

        clock.Now += TimeSpan.FromSeconds(10);
        guard.EnsureRoomFor("/pool", 0);
        Assert.Equal(2, probes);
    }

    [Fact]
    public void GetLevel_AlwaysProbesFresh()
    {
        var free = 500 * GiB;
        var guard = new DiskSpaceGuard(_ => (free, 1000 * GiB), new FakeClock());

        Assert.Equal(DiskSpaceLevel.Ok, guard.GetLevel("/pool").Level);
        free = 10 * GiB;
        Assert.Equal(DiskSpaceLevel.Critical, guard.GetLevel("/pool").Level);
    }
}
