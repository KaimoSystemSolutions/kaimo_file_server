using Kaimo_File_Server.Core.Domain;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Domain;

/// <summary>
/// Guards the value-semantics paths of <see cref="CloudSyncAdvancedSettings"/> — the
/// JSON round-trip (the persisted column) and equality (the editor's dirty-check) —
/// and that a legacy payload carrying the removed RootLevelPermissionsOnly field still
/// deserializes cleanly.
/// </summary>
public class CloudSyncAdvancedSettingsTests
{
    [Fact]
    public void JsonRoundTrip_PreservesSyncDeletions()
    {
        var settings = new CloudSyncAdvancedSettings { SyncDeletions = true };

        var restored = SyncDefinition.DeserializeAdvancedSettings(
            SyncDefinition.SerializeAdvancedSettings(settings));

        Assert.True(restored.SyncDeletions);
    }

    [Fact]
    public void Deserialize_LegacyPayloadWithRemovedField_IsIgnored()
    {
        var restored = SyncDefinition.DeserializeAdvancedSettings(
            "{\"SyncDeletions\":true,\"RootLevelPermissionsOnly\":true}");

        Assert.True(restored.SyncDeletions);
    }

    [Fact]
    public void CloneAndEquality_DistinguishSyncDeletions()
    {
        var on = new CloudSyncAdvancedSettings { SyncDeletions = true };
        var off = new CloudSyncAdvancedSettings { SyncDeletions = false };

        Assert.Equal(on, on.Clone());
        Assert.True(on.Clone().SyncDeletions);
        Assert.NotEqual(on, off);
    }

    [Fact]
    public void Defaults_UseTheLocalIndexAndTheDefaultCheckInterval()
    {
        var settings = new CloudSyncAdvancedSettings();

        Assert.Equal(PushComparisonMode.Index, settings.PushComparison);
        Assert.Null(settings.PushVerifyIntervalHours);
        Assert.Equal(TimeSpan.FromHours(24), settings.ResolvePushVerifyInterval());
    }

    [Fact]
    public void JsonRoundTrip_PreservesPushComparisonAndCheckInterval()
    {
        var settings = new CloudSyncAdvancedSettings
        {
            PushComparison = PushComparisonMode.Full,
            PushVerifyIntervalHours = 6
        };

        var restored = SyncDefinition.DeserializeAdvancedSettings(
            SyncDefinition.SerializeAdvancedSettings(settings));

        Assert.Equal(PushComparisonMode.Full, restored.PushComparison);
        Assert.Equal(6, restored.PushVerifyIntervalHours);
    }

    [Fact]
    public void Deserialize_PayloadOfAnOlderVersion_KeepsTheIndexAndTheDefaultInterval()
    {
        // Settings saved before the option existed must behave exactly as before.
        var restored = SyncDefinition.DeserializeAdvancedSettings("{\"SyncDeletions\":false}");

        Assert.Equal(PushComparisonMode.Index, restored.PushComparison);
        Assert.Null(restored.PushVerifyIntervalHours);
    }

    [Fact]
    public void CloneAndEquality_DistinguishPushComparisonAndCheckInterval()
    {
        var full = new CloudSyncAdvancedSettings { PushComparison = PushComparisonMode.Full };
        var sixHours = new CloudSyncAdvancedSettings { PushVerifyIntervalHours = 6 };

        Assert.Equal(full, full.Clone());
        Assert.Equal(PushComparisonMode.Full, full.Clone().PushComparison);
        Assert.Equal(6, sixHours.Clone().PushVerifyIntervalHours);
        Assert.NotEqual(new CloudSyncAdvancedSettings(), full);
        Assert.NotEqual(new CloudSyncAdvancedSettings(), sixHours);
        Assert.NotEqual(new CloudSyncAdvancedSettings().GetHashCode(), sixHours.GetHashCode());
    }

    [Theory]
    [InlineData(6, 6)]
    [InlineData(720, 720)]
    [InlineData(0, 1)]       // below the minimum: clamped, never "always trust the index"
    [InlineData(-5, 1)]
    [InlineData(10_000, 720)]
    public void ResolvePushVerifyInterval_ClampsToTheAllowedRange(int hours, int expectedHours)
    {
        var settings = new CloudSyncAdvancedSettings { PushVerifyIntervalHours = hours };

        Assert.Equal(TimeSpan.FromHours(expectedHours), settings.ResolvePushVerifyInterval());
    }

    [Fact]
    public void PushMirror_IsOffByDefault_RoundTripsAndTakesPartInEquality()
    {
        var mirror = new CloudSyncAdvancedSettings { PushMirror = true };

        var restored = SyncDefinition.DeserializeAdvancedSettings(
            SyncDefinition.SerializeAdvancedSettings(mirror));

        Assert.False(new CloudSyncAdvancedSettings().PushMirror);
        Assert.False(SyncDefinition.DeserializeAdvancedSettings("{\"SyncDeletions\":true}").PushMirror);
        Assert.True(restored.PushMirror);
        Assert.True(mirror.Clone().PushMirror);
        Assert.NotEqual(new CloudSyncAdvancedSettings(), mirror);
        Assert.NotEqual(new CloudSyncAdvancedSettings().GetHashCode(), mirror.GetHashCode());
    }
}
