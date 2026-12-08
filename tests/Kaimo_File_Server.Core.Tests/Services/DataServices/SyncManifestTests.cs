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

    [Theory]
    [InlineData(6, 5, true)]
    [InlineData(6, 6, false)]
    [InlineData(48, 30, true)]
    [InlineData(48, 48, false)]
    public void UsablePushIndex_HonorsTheConfiguredCheckInterval(int intervalHours, int ageHours, bool usable)
    {
        var manifest = new SyncManifest { Target = "t", FullScanAtUtc = Scanned };

        var index = SyncManifest.UsablePushIndex(manifest, "t", Scanned.AddHours(ageHours),
            TimeSpan.FromHours(intervalHours));

        Assert.Equal(usable, index is not null);
    }

    [Fact]
    public void ReadFullScanAtUtc_ReadsTheScanTimeWithoutTheIndex()
    {
        var manifest = new SyncManifest { Target = "t", FullScanAtUtc = Scanned };
        manifest.RecordFile("/a.txt", 1, Scanned);

        Assert.Equal(Scanned, SyncManifest.ReadFullScanAtUtc(manifest.Serialize()));
        Assert.Equal(DateTimeKind.Utc, SyncManifest.ReadFullScanAtUtc(manifest.Serialize())!.Value.Kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("[\"/a.txt\"]")]
    [InlineData("{not json")]
    [InlineData("{\"target\":\"t\",\"fullScanAtUtc\":null,\"paths\":[]}")]
    public void ReadFullScanAtUtc_WithoutAScanTime_IsNull(string? json)
        => Assert.Null(SyncManifest.ReadFullScanAtUtc(json));

    [Fact]
    public void RequestFullScan_MarksTheIndexUntrusted_AndKeepsTheLastScanTime()
    {
        var manifest = new SyncManifest { Target = "t", FullScanAtUtc = Scanned };
        manifest.RecordFile("/a.txt", 1, Scanned);
        var requestedAt = Scanned.AddHours(2);

        var requested = SyncManifest.Deserialize(SyncManifest.RequestFullScan(manifest.Serialize(), requestedAt));

        Assert.NotNull(requested);
        Assert.Equal(Scanned, requested!.FullScanAtUtc);
        Assert.Equal(requestedAt, requested.FullScanRequestedAtUtc);
        Assert.Equal("t", requested.Target);
        Assert.True(requested.IsUnchangedFile("/a.txt", 1, Scanned));
        // Not trusted as an index any more: the next push lists the remote completely.
        Assert.Null(SyncManifest.UsablePushIndex(requested, "t", Scanned.AddHours(3)));
    }

    [Fact]
    public void ReadPushHeader_ReadsTargetScanTimeAndRequest()
    {
        var manifest = new SyncManifest
        {
            Target = "t", FullScanAtUtc = Scanned, FullScanRequestedAtUtc = Scanned.AddHours(1)
        };
        manifest.RecordFile("/a.txt", 1, Scanned);

        var header = SyncManifest.ReadPushHeader(manifest.Serialize());

        Assert.Equal(new PushManifestHeader("t", Scanned, Scanned.AddHours(1)), header);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[\"/a.txt\"]")]
    [InlineData("{not json")]
    public void ReadPushHeader_WithoutAPushManifest_IsEmpty(string? json)
        => Assert.Equal(new PushManifestHeader(null, null, null), SyncManifest.ReadPushHeader(json));

    [Fact]
    public void ReadPushHeader_OfALargeManifest_ReadsOnlyItsHead()
    {
        // The detail view reads the header on every render: it must not copy the whole index.
        var manifest = new SyncManifest { Target = "t", FullScanAtUtc = Scanned };
        for (int i = 0; i < 50_000; i++)
            manifest.RecordFile($"/folder/some-longer-file-name-{i}.txt", i, Scanned);
        string json = manifest.Serialize();
        SyncManifest.ReadPushHeader(json); // warm-up

        long before = GC.GetAllocatedBytesForCurrentThread();
        var header = SyncManifest.ReadPushHeader(json);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(Scanned, header.FullScanAtUtc);
        Assert.True(allocated < json.Length / 10, $"allocated {allocated} bytes for a {json.Length}-char manifest");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{not json")]
    public void RequestFullScan_WithoutAManifest_IsNull(string? json)
        => Assert.Null(SyncManifest.RequestFullScan(json));
}
