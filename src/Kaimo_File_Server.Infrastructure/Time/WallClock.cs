namespace Kaimo_File_Server.Infrastructure.Time;

/// <summary>
/// Converts a wall-clock time of a schedule into a UTC instant without ever dropping it:
/// a time inside the spring-forward gap is taken with the offset in force before the gap
/// (02:30 in Berlin becomes 03:30 CEST), a time that exists twice maps to its first occurrence.
/// </summary>
public static class WallClock
{
    public static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
        {
            // The same wall time one day earlier lies before the transition, so it carries
            // the offset the clock had before it jumped.
            var before = zone.GetUtcOffset(local.AddDays(-1));
            return DateTime.SpecifyKind(local - before, DateTimeKind.Utc);
        }
        if (zone.IsAmbiguousTime(local))
        {
            // First occurrence = the larger (daylight) offset = the earlier UTC instant.
            var offset = zone.GetAmbiguousTimeOffsets(local).Max();
            return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
        }
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    /// <summary>
    /// The wall-clock time a schedule time actually fires at on <paramref name="date"/>
    /// (unchanged on normal days, moved past the gap on the spring-forward day).
    /// </summary>
    public static TimeOnly Effective(DateOnly date, TimeOnly time, TimeZoneInfo zone)
        => TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(ToUtc(date.ToDateTime(time), zone), zone));
}
