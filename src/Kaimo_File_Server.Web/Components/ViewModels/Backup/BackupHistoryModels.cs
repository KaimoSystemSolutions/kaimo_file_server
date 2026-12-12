using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Infrastructure.Backup.Restic;

namespace Kaimo_File_Server.Web.Components.ViewModels.Backup;

/// <summary>What a day of a job's history stands for.</summary>
public enum BackupDayState
{
    /// <summary>No run, and none was due as far as the current schedule tells.</summary>
    NoRun,
    Ran,
    /// <summary>A scheduled backup was due, but nothing ran.</summary>
    Missed,
    /// <summary>Today, with the first scheduled run still ahead.</summary>
    Upcoming,
}

/// <summary>The part of a day bar that stands for one outcome; <see cref="Count"/> runs ended (or are) in <see cref="Status"/>.</summary>
public sealed record BackupDaySegment(BackupRunStatus Status, int Count);

/// <param name="Runs">In time order.</param>
/// <param name="SlotUtc">The missed or upcoming start time; null for the other states.</param>
public sealed record BackupDay(DateOnly Date, BackupDayState State, IReadOnlyList<BackupRunSummary> Runs, DateTime? SlotUtc)
{
    /// <summary>One segment per outcome, problems first, so a bar never has more than five parts however many runs a day has.</summary>
    public IReadOnlyList<BackupDaySegment> Segments { get; } = Runs
        .GroupBy(r => Outcome(r.Status))
        .OrderBy(g => Array.IndexOf(Order, g.Key))
        .Select(g => new BackupDaySegment(g.Key, g.Count()))
        .ToList();

    private static readonly BackupRunStatus[] Order =
        [BackupRunStatus.Failed, BackupRunStatus.SucceededWithWarnings, BackupRunStatus.Running, BackupRunStatus.Cancelled, BackupRunStatus.Succeeded];

    private static BackupRunStatus Outcome(BackupRunStatus status) => status switch
    {
        BackupRunStatus.Interrupted => BackupRunStatus.Failed,
        BackupRunStatus.Queued => BackupRunStatus.Running,
        _ => status,
    };
}
