using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Infrastructure.Backup.Restic;

namespace Kaimo_File_Server.Web.Components.ViewModels.Backup;

/// <summary>Turns a job's runs and schedule into the overview's day bars.</summary>
public static class BackupJobHistory
{
    public const int Days = 14;

    /// <summary>The scheduler polls once a minute; until then a slot that just passed is not missed.</summary>
    private static readonly TimeSpan StartGrace = TimeSpan.FromMinutes(3);

    /// <summary>
    /// The last <see cref="Days"/> days, oldest first. A day without runs is "missed" only if a slot of
    /// the current schedule was due after the job's last configuration change: older schedules are not stored.
    /// </summary>
    /// <param name="scheduleZone">The server time zone, in which the schedule's times are meant.</param>
    /// <param name="displayZone">The viewer's time zone, which decides on which day a run is shown.</param>
    /// <param name="schedulerRuns">False when no schedule is executed at all (read-only demo).</param>
    public static IReadOnlyList<BackupDay> Build(BackupJob job, IReadOnlyList<BackupRunSummary> runs, DateTime nowUtc,
        TimeZoneInfo scheduleZone, TimeZoneInfo displayZone, bool schedulerRuns = true)
    {
        DateOnly DayOf(DateTime utc) => DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), displayZone));

        var today = DayOf(nowUtc);
        var runsByDay = runs.OrderBy(Start).ToLookup(r => DayOf(Start(r)));
        var windowStart = nowUtc.AddDays(-Days - 1);
        var slots = job.Enabled && schedulerRuns
            ? BackupScheduleCalculator.SlotsBetween(job.Schedule,
                job.UpdatedAtUtc > windowStart ? job.UpdatedAtUtc : windowStart, nowUtc.AddDays(1), scheduleZone)
            : [];
        // A long run keeps later slots from starting, and a slot just before midnight starts after it.
        bool Covered(DateTime slot) => runs.Any(r => r.QueuedAtUtc <= slot + StartGrace && End(r) >= slot);
        // An interrupted run is closed at the next server start; counting that would hide the outage.
        DateTime End(BackupRunSummary r) => r.Status == BackupRunStatus.Interrupted ? Start(r) : r.FinishedAtUtc ?? nowUtc;
        var missed = slots.Where(s => s <= nowUtc - StartGrace && !Covered(s)).ToLookup(DayOf);
        var upcoming = slots.Where(s => s > nowUtc).ToLookup(DayOf);

        return Enumerable.Range(0, Days).Select(i =>
        {
            var date = today.AddDays(i - Days + 1);
            if (runsByDay.Contains(date))
                return new BackupDay(date, BackupDayState.Ran, runsByDay[date].ToList(), null);
            if (missed.Contains(date))
                return new BackupDay(date, BackupDayState.Missed, [], missed[date].First());
            return upcoming.Contains(date)
                ? new BackupDay(date, BackupDayState.Upcoming, [], upcoming[date].First())
                : new BackupDay(date, BackupDayState.NoRun, [], null);
        }).ToList();
    }

    /// <summary>When a run began; a queued one counts from when it was queued.</summary>
    public static DateTime Start(BackupRunSummary run) => run.StartedAtUtc ?? run.QueuedAtUtc;
}
