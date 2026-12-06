using Kaimo_File_Server.Core.Services.CloudSync;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Services.DataServices;

/// <summary>
/// The persisted sync manifest: the plain path list older versions wrote, and the push index
/// (file size and modification time per path, plus the target it was built for).
/// </summary>
public sealed class SyncManifestTests
{
    private static readonly DateTime Scanned = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Deserialize_PlainPathList_StillReads()
    {
        var manifest = SyncManifest.Deserialize("[\"/a.txt\",\"/sub\"]");

        Assert.NotNull(manifest);
        Assert.Equal(["/a.txt", "/sub"], manifest!.Paths.Order());
        Assert.Empty(manifest.Files);
        Assert.Null(manifest.Target);
    }

    [Fact]
    public void Serialize_WithoutIndex_WritesPlainPathList()
    {
        // Pull and two-way manifests keep the format older readers understand.
        var json = new SyncManifest(["/a.txt"]).Serialize();

        Assert.Equal("[\"/a.txt\"]", json);
    }

    [Fact]
    public void Serialize_WithIndex_RoundTripsPathsStatsTargetAndScanTime()
    {
        var modified = new DateTime(2026, 11, 30, 12, 34, 56, 789, DateTimeKind.Utc).AddTicks(1234);
        var manifest = new SyncManifest { Target = "conn|/remote|share|docs", FullScanAtUtc = Scanned };
        manifest.Paths.Add("/sub");
        manifest.RecordFile("/sub/a.txt", 42, modified);

        var read = SyncManifest.Deserialize(manifest.Serialize());

        Assert.NotNull(read);
        Assert.Equal(["/sub", "/sub/a.txt"], read!.Paths.Order());
        Assert.True(read.IsUnchangedFile("/sub/a.txt", 42, modified));
        Assert.False(read.IsUnchangedFile("/sub", 0, DateTime.MinValue));
        Assert.Equal("conn|/remote|share|docs", read.Target);
        Assert.Equal(Scanned, read.FullScanAtUtc);
        Assert.Equal(DateTimeKind.Utc, read.FullScanAtUtc!.Value.Kind);
    }

    [Theory]
    [InlineData(43, 0)]      // size changed
    [InlineData(42, 1)]      // one tick newer
    public void IsUnchangedFile_AnyDifference_IsAChange(long size, long extraTicks)
    {
        var modified = Scanned.AddHours(-1);
        var manifest = new SyncManifest();
        manifest.RecordFile("/a.txt", 42, modified);

        Assert.False(manifest.IsUnchangedFile("/a.txt", size, modified.AddTicks(extraTicks)));
        Assert.False(manifest.IsUnchangedFile("/unknown.txt", 42, modified));
    }

    [Fact]
    public void Deserialize_Garbage_ReturnsNull()
    {
        Assert.Null(SyncManifest.Deserialize("{not json"));
        Assert.Null(SyncManifest.Deserialize(""));
    }

    [Fact]
    public void UsablePushIndex_SameTargetWithinInterval_IsReturned()
    {
        var manifest = new SyncManifest { Target = "t", FullScanAtUtc = Scanned };

        Assert.Same(manifest, SyncManifest.UsablePushIndex(manifest, "t", Scanned.AddHours(23)));
    }

    [Fact]
    public void UsablePushIndex_RejectsOtherTargetStaleScanClockSkewAndMissingIndex()
    {
        var manifest = new SyncManifest { Target = "t", FullScanAtUtc = Scanned };

        // Another remote folder, connection or local folder: the index describes a different pair.
        Assert.Null(SyncManifest.UsablePushIndex(manifest, "other", Scanned.AddHours(1)));
        // Due for the periodic full scan, which catches changes made directly on the remote.
        Assert.Null(SyncManifest.UsablePushIndex(manifest, "t", Scanned + SyncManifest.PushFullScanInterval));
        // Clock moved backwards: the age is unknown.
        Assert.Null(SyncManifest.UsablePushIndex(manifest, "t", Scanned.AddMinutes(-1)));
        // A manifest of an older version, a pull or a two-way run carries no index.
        Assert.Null(SyncManifest.UsablePushIndex(new SyncManifest(["/a.txt"]), "t", Scanned));
        Assert.Null(SyncManifest.UsablePushIndex(null, "t", Scanned));
    }
}
