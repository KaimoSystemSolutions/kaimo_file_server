using Xunit;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Infrastructure.Backup;
using Kaimo_File_Server.Infrastructure.Backup.Restic;
using Microsoft.Extensions.Configuration;

namespace Kaimo_File_Server.Infrastructure.Tests.Backup;

/// <summary>
/// Pure logic of the restic file backup: schedule math, backend mapping, CLI arguments,
/// exit-code mapping, output parsing, source guards and release/visibility rules.
/// </summary>
public partial class ResticBackupTests
{
    // ─────────────── Schedule ───────────────

    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static DateTime Utc(int y, int mo, int d, int h, int mi = 0) => new(y, mo, d, h, mi, 0, DateTimeKind.Utc);
    private static BackupSchedule Daily(params (int H, int M)[] times) => new()
    {
        Times = times.Select(t => new TimeOnly(t.H, t.M)).ToList(),
        Days = Enum.GetValues<DayOfWeek>().ToList(),
    };

    [Fact]
    public void FindDueSlot_ReturnsSlotThatJustPassed()
    {
        // 02:00 Berlin (CEST, UTC+2) on 2026-10-05 = 00:00 UTC.
        var slot = BackupScheduleCalculator.FindDueSlot(Daily((2, 0)), Utc(2026, 10, 5, 1, 30), Berlin,
            Utc(2026, 10, 4, 12), TimeSpan.FromDays(7));
        Assert.Equal(Utc(2026, 10, 5, 0), slot);
    }

    [Fact]
    public void FindDueSlot_NothingDueBeforeTheNextSlot()
    {
        var slot = BackupScheduleCalculator.FindDueSlot(Daily((2, 0)), Utc(2026, 10, 4, 23, 30), Berlin,
            Utc(2026, 10, 4, 12), TimeSpan.FromDays(7));
        Assert.Null(slot);
    }

    [Fact]
    public void FindDueSlot_SeveralMissedSlots_CollapseIntoTheNewestOne()
    {
        var slot = BackupScheduleCalculator.FindDueSlot(Daily((2, 0), (14, 0)), Utc(2026, 10, 5, 1), Berlin,
            Utc(2026, 10, 1, 0, 30), TimeSpan.FromDays(7));
        Assert.Equal(Utc(2026, 10, 5, 0), slot);
    }

    [Fact]
    public void FindDueSlot_IgnoresSlotsOlderThanTheCatchUpWindow()
    {
        // Mondays only; on Sunday 2026-10-04 the last Monday (09-28) is 6.5 days ago.
        var schedule = new BackupSchedule { Times = [new TimeOnly(2, 0)], Days = [DayOfWeek.Monday] };
        Assert.Null(BackupScheduleCalculator.FindDueSlot(schedule, Utc(2026, 10, 4, 12), Berlin,
            Utc(2026, 9, 1, 0), TimeSpan.FromDays(3)));
        Assert.Equal(Utc(2026, 9, 28, 0), BackupScheduleCalculator.FindDueSlot(schedule, Utc(2026, 10, 4, 12), Berlin,
            Utc(2026, 9, 1, 0), TimeSpan.FromDays(7)));
    }

    [Fact]
    public void SlotsBetween_ListsEverySlotOfTheWindowInOrder_AcrossTheDstChange()
    {
        // Berlin leaves DST on 2026-10-25: 02:00 local is 00:00 UTC before and 01:00 UTC after.
        var slots = BackupScheduleCalculator.SlotsBetween(Daily((14, 0), (2, 0)), Utc(2026, 10, 24, 1), Utc(2026, 10, 26, 1), Berlin);

        Assert.Equal(
            [Utc(2026, 10, 24, 12), Utc(2026, 10, 25, 0), Utc(2026, 10, 25, 13), Utc(2026, 10, 26, 1)],
            slots);
    }

    [Fact]
    public void SlotsBetween_IsEmptyWithoutAScheduleOrWindow()
    {
        Assert.Empty(BackupScheduleCalculator.SlotsBetween(new BackupSchedule(), Utc(2026, 10, 1, 0), Utc(2026, 10, 9, 0), Berlin));
        Assert.Empty(BackupScheduleCalculator.SlotsBetween(Daily((2, 0)), Utc(2026, 10, 9, 0), Utc(2026, 10, 1, 0), Berlin));
    }

    [Fact]
    public void FindDueSlot_HonorsWeekdayFilter()
    {
        var schedule = new BackupSchedule { Times = [new TimeOnly(2, 0)], Days = [DayOfWeek.Tuesday] };
        // Monday 2026-10-05 03:00 local: no Tuesday slot since the last handled one.
        Assert.Null(BackupScheduleCalculator.FindDueSlot(schedule, Utc(2026, 10, 5, 1), Berlin,
            Utc(2026, 9, 30, 0), TimeSpan.FromDays(7)));
    }

    [Fact]
    public void FindDueSlot_StartTimeInsideTheDstGap_RunsRightAfterTheGap()
    {
        // 2026-03-29 02:30 does not exist in Berlin (02:00 → 03:00). A backup must not be
        // dropped: it runs as if the clock had not jumped yet, at 03:30 CEST = 01:30 UTC.
        Assert.Equal(Utc(2026, 3, 29, 1, 30), BackupScheduleCalculator.FindDueSlot(Daily((2, 30)), Utc(2026, 3, 29, 10), Berlin,
            Utc(2026, 3, 28, 12), TimeSpan.FromDays(7)));
    }

    [Fact]
    public void FindDueSlot_TwoStartTimesInsideTheDstGap_StayTwoSeparateRuns()
    {
        var schedule = Daily((2, 0), (2, 30));
        var first = BackupScheduleCalculator.FindDueSlot(schedule, Utc(2026, 3, 29, 1, 10), Berlin,
            Utc(2026, 3, 28, 12), TimeSpan.FromDays(7));
        Assert.Equal(Utc(2026, 3, 29, 1, 0), first);
        Assert.Equal(Utc(2026, 3, 29, 1, 30), BackupScheduleCalculator.FindDueSlot(schedule, Utc(2026, 3, 29, 1, 40), Berlin,
            first!.Value, TimeSpan.FromDays(7)));
    }

    [Fact]
    public void FindDueSlot_DstGapDay_NotDueBeforeTheShiftedStart()
        => Assert.Null(BackupScheduleCalculator.FindDueSlot(Daily((2, 30)), Utc(2026, 3, 29, 1, 15), Berlin,
            Utc(2026, 3, 28, 12), TimeSpan.FromDays(7)));

    [Fact]
    public void NextSlot_OnTheDstGapDay_ShowsTheShiftedStart()
        => Assert.Equal(Utc(2026, 3, 29, 1, 30), BackupScheduleCalculator.NextSlot(Daily((2, 30)), Utc(2026, 3, 28, 22), Berlin));

    [Fact]
    public void FindDueSlot_DstGapInAnotherZone_RunsRightAfterTheGap()
    {
        // New York 2026-03-08: 02:00 EST → 03:00 EDT; 02:30 runs at 03:30 EDT = 07:30 UTC.
        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        Assert.Equal(Utc(2026, 3, 8, 7, 30), BackupScheduleCalculator.FindDueSlot(Daily((2, 30)), Utc(2026, 3, 8, 12), newYork,
            Utc(2026, 3, 7, 12), TimeSpan.FromDays(7)));
    }

    [Fact]
    public void FindDueSlot_AmbiguousStartTime_DoesNotRunAgainAtTheSecondOccurrence()
    {
        // After the first run (00:30 UTC) the repeated 02:30 CET (01:30 UTC) is not a new slot.
        Assert.Null(BackupScheduleCalculator.FindDueSlot(Daily((2, 30)), Utc(2026, 10, 25, 1, 45), Berlin,
            Utc(2026, 10, 25, 0, 30), TimeSpan.FromDays(7)));
    }

    [Fact]
    public void FindDueSlot_RunsAmbiguousStartTimeOnceAtItsFirstOccurrence()
    {
        // 2026-10-25 02:30 exists twice (CEST 00:30 UTC, CET 01:30 UTC).
        var first = BackupScheduleCalculator.FindDueSlot(Daily((2, 30)), Utc(2026, 10, 25, 3), Berlin,
            Utc(2026, 10, 24, 12), TimeSpan.FromDays(7));
        Assert.Equal(Utc(2026, 10, 25, 0, 30), first);
        Assert.Null(BackupScheduleCalculator.FindDueSlot(Daily((2, 30)), Utc(2026, 10, 25, 3), Berlin,
            first!.Value, TimeSpan.FromDays(7)));
    }

    [Fact]
    public void FindDueSlot_EmptySchedule_NeverRuns()
        => Assert.Null(BackupScheduleCalculator.FindDueSlot(new BackupSchedule(), Utc(2026, 10, 5, 1), Berlin,
            Utc(2026, 1, 1, 0), TimeSpan.FromDays(7)));

    [Fact]
    public void NextSlot_ReturnsTheNextStart()
        => Assert.Equal(Utc(2026, 10, 5, 12), BackupScheduleCalculator.NextSlot(Daily((2, 0), (14, 0)), Utc(2026, 10, 5, 1), Berlin));
}
