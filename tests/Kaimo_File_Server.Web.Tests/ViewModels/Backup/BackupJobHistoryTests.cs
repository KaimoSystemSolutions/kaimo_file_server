using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Infrastructure.Backup.Restic;
using Kaimo_File_Server.Web.Components.ViewModels.Backup;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Backup;

/// <summary>
/// One job's last 14 days for the overview: runs grouped by the viewer's day, the segments of a
/// day bar, and days on which a scheduled backup did not run at all.
/// </summary>
public class BackupJobHistoryTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    // Saturday 2026-12-12, 13:00 in Berlin.
    private static readonly DateTime Now = new(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = new(2026, 12, 12);

    private static BackupJob Job(params TimeOnly[] times) => new()
    {
        Name = "Nightly",
        UpdatedAtUtc = Now.AddDays(-60),
        Schedule = new BackupSchedule { Times = [.. times], Days = [.. Enum.GetValues<DayOfWeek>()] },
    };

    private static BackupRunSummary Run(DateTime startedUtc, BackupRunStatus status = BackupRunStatus.Succeeded, double minutes = 5)
        => new(Guid.NewGuid(), Guid.Empty, status, BackupRunTrigger.Scheduled, startedUtc, startedUtc,
            status is BackupRunStatus.Running or BackupRunStatus.Queued ? null : startedUtc.AddMinutes(minutes), 0, 0, null);

    private static IReadOnlyList<BackupDay> Build(BackupJob job, params BackupRunSummary[] runs)
        => BackupJobHistory.Build(job, runs, Now, Berlin, Berlin);

    private static BackupDay On(IReadOnlyList<BackupDay> days, DateOnly date) => Assert.Single(days, d => d.Date == date);

    [Fact]
    public void FourteenDays_OldestFirst_EndingToday()
    {
        var days = Build(Job());

        Assert.Equal(14, days.Count);
        Assert.Equal(Today.AddDays(-13), days[0].Date);
        Assert.Equal(Today, days[^1].Date);
    }

    [Fact]
    public void Runs_BelongToTheViewersDay_InTimeOrder()
    {
        // 23:30 UTC on the 10th is 00:30 on the 11th in Berlin.
        var late = Run(new DateTime(2026, 12, 10, 23, 30, 0, DateTimeKind.Utc));
        var noon = Run(new DateTime(2026, 12, 11, 11, 0, 0, DateTimeKind.Utc));

        var days = Build(Job(), noon, late);

        Assert.Equal([late, noon], On(days, new DateOnly(2026, 12, 11)).Runs);
        Assert.Empty(On(days, new DateOnly(2026, 12, 10)).Runs);
    }

    [Fact]
    public void QueuedRun_CountsOnTheDayItWasQueued()
    {
        var queued = Run(Now, BackupRunStatus.Queued) with { StartedAtUtc = null };

        Assert.Equal([queued], On(Build(Job(), queued), Today).Runs);
    }

    [Fact]
    public void Segments_OnePerOutcome_ProblemsFirst()
    {
        var day = Today.ToDateTime(new TimeOnly(1, 0));
        var segments = On(Build(Job(),
            Run(day), Run(day.AddHours(1)), Run(day.AddHours(2), BackupRunStatus.Failed), Run(day.AddHours(3), BackupRunStatus.Interrupted),
            Run(day.AddHours(4), BackupRunStatus.SucceededWithWarnings), Run(day.AddHours(5), BackupRunStatus.Cancelled),
            Run(day.AddHours(6), BackupRunStatus.Running)), Today).Segments;

        Assert.Equal(
            [
                (BackupRunStatus.Failed, 2), (BackupRunStatus.SucceededWithWarnings, 1), (BackupRunStatus.Running, 1),
                (BackupRunStatus.Cancelled, 1), (BackupRunStatus.Succeeded, 2),
            ],
            segments.Select(s => (s.Status, s.Count)));
    }

    [Fact]
    public void ScheduledDayWithoutARun_IsMissed()
    {
        var days = Build(Job(new TimeOnly(2, 0)), Run(new DateTime(2026, 12, 12, 1, 0, 0, DateTimeKind.Utc)));

        var missed = On(days, Today.AddDays(-1));
        Assert.Equal(BackupDayState.Missed, missed.State);
        Assert.Equal(new DateTime(2026, 12, 11, 1, 0, 0), missed.SlotUtc);
        Assert.Equal(BackupDayState.Ran, On(days, Today).State);
    }

    [Fact]
    public void DaysBeforeTheLastConfigurationChange_AreNeverMissed()
    {
        // Older schedules are not stored, so nothing can be said about those days.
        var job = Job(new TimeOnly(2, 0));
        job.UpdatedAtUtc = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

        var days = Build(job);

        Assert.Equal(BackupDayState.NoRun, On(days, new DateOnly(2026, 12, 10)).State);
        Assert.Equal(BackupDayState.Missed, On(days, new DateOnly(2026, 12, 11)).State);
    }

    [Fact]
    public void UnscheduledWeekday_HasNoRun()
    {
        var job = Job(new TimeOnly(2, 0));
        job.Schedule.Days = [DayOfWeek.Friday];

        var days = Build(job);

        Assert.Equal(BackupDayState.Missed, On(days, new DateOnly(2026, 12, 11)).State); // Friday
        Assert.Equal(BackupDayState.NoRun, On(days, new DateOnly(2026, 12, 10)).State);
    }

    [Fact]
    public void Today_BeforeItsSlot_IsUpcoming()
    {
        var today = On(Build(Job(new TimeOnly(22, 0))), Today);

        Assert.Equal(BackupDayState.Upcoming, today.State);
        Assert.Equal(new DateTime(2026, 12, 12, 21, 0, 0), today.SlotUtc);
    }

    [Fact]
    public void SlotThatJustPassed_IsNotMissedYet()
    {
        // The scheduler polls once a minute.
        Assert.NotEqual(BackupDayState.Missed, On(Build(Job(new TimeOnly(12, 59))), Today).State);
    }

    [Fact]
    public void DisabledJobOrStoppedScheduler_MissesNothing()
    {
        var disabled = Job(new TimeOnly(2, 0));
        disabled.Enabled = false;

        Assert.All(Build(disabled), d => Assert.Equal(BackupDayState.NoRun, d.State));
        Assert.All(BackupJobHistory.Build(Job(new TimeOnly(2, 0)), [], Now, Berlin, Berlin, schedulerRuns: false),
            d => Assert.Equal(BackupDayState.NoRun, d.State));
    }

    [Fact]
    public void SlotCoveredByARunOfAnotherDay_IsNotMissed()
    {
        var job = Job(new TimeOnly(2, 0));
        // A backup that runs for 30 hours keeps the next slot from starting another one.
        var longRun = Run(new DateTime(2026, 12, 10, 1, 0, 0, DateTimeKind.Utc), minutes: 30 * 60);
        Assert.NotEqual(BackupDayState.Missed, On(Build(job, longRun), new DateOnly(2026, 12, 11)).State);

        // The 23:59 slot is picked up shortly after midnight and shows on the next day.
        var lateSlot = Job(new TimeOnly(23, 59));
        var afterMidnight = Run(new DateTime(2026, 12, 10, 23, 0, 30, DateTimeKind.Utc));
        Assert.NotEqual(BackupDayState.Missed, On(Build(lateSlot, afterMidnight), new DateOnly(2026, 12, 10)).State);
    }

    [Fact]
    public void DaysTheServerWasDown_AfterACrashDuringABackup_AreMissed()
    {
        // Recovery ends an interrupted run at the next server start, here two days after the crash.
        var crashed = Run(new DateTime(2026, 12, 9, 1, 0, 30, DateTimeKind.Utc), BackupRunStatus.Interrupted, minutes: 2.5 * 24 * 60);

        var days = Build(Job(new TimeOnly(2, 0)), crashed);

        Assert.Equal(BackupDayState.Ran, On(days, new DateOnly(2026, 12, 9)).State);
        Assert.Equal(BackupDayState.Missed, On(days, new DateOnly(2026, 12, 10)).State);
        Assert.Equal(BackupDayState.Missed, On(days, new DateOnly(2026, 12, 11)).State);
    }

    [Fact]
    public void ScheduleZoneAndViewerZone_MayDiffer()
    {
        // 02:00 in Berlin is 20:00 of the previous day in New York.
        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var job = Job(new TimeOnly(2, 0));
        job.Schedule.Days = [DayOfWeek.Friday]; // Friday the 11th

        var days = BackupJobHistory.Build(job, [], Now, Berlin, newYork);

        Assert.Equal(BackupDayState.Missed, On(days, new DateOnly(2026, 12, 10)).State);
        Assert.Equal(BackupDayState.NoRun, On(days, new DateOnly(2026, 12, 11)).State);
    }

    [Fact]
    public void Sort_ProblemsThenWarningsThenName_DisabledLast()
    {
        BackupJobView View(string name, BackupRunStatus status, bool enabled = true)
        {
            var job = Job();
            (job.Name, job.LastStatus, job.Enabled) = (name, status, enabled);
            return new BackupJobView(job, "NAS", []);
        }

        var sorted = BackupOverviewStatus.SortJobs(
        [
            View("b fine", BackupRunStatus.Succeeded), View("a off", BackupRunStatus.Failed, enabled: false),
            View("c warning", BackupRunStatus.SucceededWithWarnings), View("A fine", BackupRunStatus.Succeeded),
            View("d failed", BackupRunStatus.Failed),
        ], Now);

        Assert.Equal(["d failed", "c warning", "A fine", "b fine", "a off"], sorted.Select(v => v.Job.Name));
    }
}
