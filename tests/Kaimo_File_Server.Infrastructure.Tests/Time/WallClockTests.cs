using Kaimo_File_Server.Infrastructure.Time;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Time;

/// <summary>
/// Wall-clock → UTC conversion used by every scheduler. A time inside the spring-forward gap
/// still maps to an instant (right after the gap, as if the clock had not jumped yet), and a
/// time that exists twice maps to its first occurrence, so a schedule never silently drops a run.
/// </summary>
public sealed class WallClockTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    [Fact]
    public void Normal_time_converts_with_the_current_offset()
        => Assert.Equal(Utc(2026, 7, 1, 0, 30), WallClock.ToUtc(Local(2026, 7, 1, 2, 30), Berlin));

    [Theory]
    [InlineData(2, 0, 1, 0)]   // 03:00 CEST
    [InlineData(2, 30, 1, 30)] // 03:30 CEST
    [InlineData(2, 59, 1, 59)]
    public void Time_inside_the_spring_gap_maps_right_after_the_gap(int h, int m, int utcH, int utcM)
        => Assert.Equal(Utc(2026, 3, 29, utcH, utcM), WallClock.ToUtc(Local(2026, 3, 29, h, m), Berlin));

    [Fact]
    public void Ambiguous_autumn_time_maps_to_its_first_occurrence()
        => Assert.Equal(Utc(2026, 10, 25, 0, 30), WallClock.ToUtc(Local(2026, 10, 25, 2, 30), Berlin));

    [Fact]
    public void Utc_zone_is_the_identity()
        => Assert.Equal(Utc(2026, 3, 29, 2, 30), WallClock.ToUtc(Local(2026, 3, 29, 2, 30), TimeZoneInfo.Utc));

    [Fact]
    public void Utc_result_has_utc_kind()
        => Assert.Equal(DateTimeKind.Utc, WallClock.ToUtc(Local(2026, 3, 29, 2, 30), Berlin).Kind);

    private static DateTime Local(int y, int mo, int d, int h, int mi) => new(y, mo, d, h, mi, 0, DateTimeKind.Unspecified);
    private static DateTime Utc(int y, int mo, int d, int h, int mi) => new(y, mo, d, h, mi, 0, DateTimeKind.Utc);
}
