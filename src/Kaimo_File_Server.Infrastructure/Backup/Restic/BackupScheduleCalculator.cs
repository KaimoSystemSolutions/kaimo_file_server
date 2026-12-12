using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Infrastructure.Time;

namespace Kaimo_File_Server.Infrastructure.Backup.Restic;

/// <summary>
/// Pure schedule math for backup jobs: fixed local start times on selected weekdays.
/// Missed slots (server down) collapse into exactly one catch-up run, bounded by a maximum
/// age. A start time that does not exist (DST gap) runs right after the gap (02:30 → 03:30);
/// one that exists twice (DST overlap) runs once, at its first occurrence. See <see cref="WallClock"/>.
/// </summary>
public static class BackupScheduleCalculator
{
    public static readonly TimeSpan DefaultMaxCatchUp = TimeSpan.FromDays(7);

    /// <summary>
    /// The newest slot in (<paramref name="lastHandledUtc"/>, <paramref name="nowUtc"/>] that is
    /// not older than <paramref name="maxCatchUp"/>, or null when nothing is due.
    /// </summary>
    public static DateTime? FindDueSlot(
        BackupSchedule schedule, DateTime nowUtc, TimeZoneInfo zone, DateTime lastHandledUtc, TimeSpan maxCatchUp)
    {
        if (schedule.IsEmpty)
            return null;
        var earliest = Max(lastHandledUtc, nowUtc - maxCatchUp);
        var localToday = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone).Date;
        // One extra day on each side absorbs any UTC offset.
        var days = (int)Math.Ceiling(maxCatchUp.TotalDays) + 1;
        for (var d = 0; d <= days; d++)
        {
            var date = localToday.AddDays(-d);
            foreach (var slot in SlotsOn(schedule, date, zone).OrderByDescending(s => s))
            {
                if (slot > nowUtc) continue;
                if (slot <= earliest) return null;
                return slot;
            }
        }
        return null;
    }

    /// <summary>The next slot strictly after <paramref name="nowUtc"/> (for display), or null.</summary>
    public static DateTime? NextSlot(BackupSchedule schedule, DateTime nowUtc, TimeZoneInfo zone)
    {
        if (schedule.IsEmpty)
            return null;
        var localToday = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone).Date;
        for (var d = -1; d <= 8; d++)
        {
            var next = SlotsOn(schedule, localToday.AddDays(d), zone).Where(s => s > nowUtc).OrderBy(s => s).FirstOrDefault();
            if (next != default)
                return next;
        }
        return null;
    }

    /// <summary>Every slot in [<paramref name="fromUtc"/>, <paramref name="toUtc"/>], oldest first.</summary>
    public static IReadOnlyList<DateTime> SlotsBetween(BackupSchedule schedule, DateTime fromUtc, DateTime toUtc, TimeZoneInfo zone)
    {
        var slots = new List<DateTime>();
        if (schedule.IsEmpty)
            return slots;
        // One extra day on each side absorbs any UTC offset.
        for (var date = fromUtc.Date.AddDays(-1); date <= toUtc.Date.AddDays(1); date = date.AddDays(1))
            slots.AddRange(SlotsOn(schedule, date, zone).Where(s => s >= fromUtc && s <= toUtc));
        slots.Sort();
        return slots;
    }

    /// <summary>Most days between two consecutive scheduled weekdays (7 for once a week, 1 for daily, 0 if unscheduled).</summary>
    public static int LongestGapDays(BackupSchedule schedule)
    {
        if (schedule.IsEmpty)
            return 0;
        var days = schedule.Days.Select(d => (int)d).Distinct().Order().ToList();
        var gap = 7 - days[^1] + days[0];
        for (var i = 1; i < days.Count; i++)
            gap = Math.Max(gap, days[i] - days[i - 1]);
        return gap;
    }

    private static IEnumerable<DateTime> SlotsOn(BackupSchedule schedule, DateTime localDate, TimeZoneInfo zone)
    {
        if (!schedule.Days.Contains(localDate.DayOfWeek))
            yield break;
        foreach (var time in schedule.Times.Distinct())
        {
            yield return WallClock.ToUtc(localDate.Add(time.ToTimeSpan()), zone);
        }
    }

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}
