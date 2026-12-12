using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Infrastructure.Backup.Restic;
using Kaimo_File_Server.Web.Components.Shared;

namespace Kaimo_File_Server.Web.Components.ViewModels.Backup;

/// <summary>Why the backup overview lists an object; the overview words it.</summary>
public enum BackupAttentionReason
{
    NoRepositories,
    NoJobs,
    RepositoryKitPending,
    RepositoryError,
    RepositoryCheckFailed,
    JobFailed,
    JobOverdue,
    JobWarnings,
}

/// <summary>One status message of the backup overview; <paramref name="Id"/> is the job or repository (null for setup hints).</summary>
public sealed record BackupAttention(BackupAttentionReason Reason, StatusTone Tone, Guid? Id, string Name)
{
    public bool IsRepository => Reason is BackupAttentionReason.NoRepositories or BackupAttentionReason.RepositoryKitPending
        or BackupAttentionReason.RepositoryError or BackupAttentionReason.RepositoryCheckFailed;
}

/// <summary>
/// Reads job and repository state into the overview's status messages and job order.
/// Uses the same rules as the job list and the start page (failed → problem; overdue or
/// warnings → warning; disabled objects are not reported).
/// </summary>
public static class BackupOverviewStatus
{
    /// <summary>True when no job exists and the only messages are setup hints: the overview then says "not set up yet" instead of counting problems.</summary>
    public static bool NothingSetUp(IReadOnlyList<BackupJobView> jobs, IReadOnlyList<BackupAttention> attention)
        => jobs.Count == 0 && attention.Count > 0
           && attention.All(i => i.Reason is BackupAttentionReason.NoRepositories or BackupAttentionReason.NoJobs);

    /// <param name="repositories">Null when the actor does not manage repositories (they are not checked then).</param>
    public static IReadOnlyList<BackupAttention> Attention(
        IReadOnlyList<BackupJobView> jobs, IReadOnlyList<BackupRepositoryView>? repositories, bool canManageJobs, DateTime nowUtc)
    {
        var items = new List<BackupAttention>();
        if (repositories is { Count: 0 })
            items.Add(new(BackupAttentionReason.NoRepositories, StatusTone.Warning, null, string.Empty));
        if (jobs.Count == 0 && canManageJobs)
            items.Add(new(BackupAttentionReason.NoJobs, StatusTone.Warning, null, string.Empty));

        foreach (var repo in (repositories ?? []).Select(v => v.Repository))
        {
            BackupAttentionReason? reason = repo.State switch
            {
                BackupRepositoryState.Disabled => null,
                BackupRepositoryState.PendingRecoveryKit => BackupAttentionReason.RepositoryKitPending,
                _ when !string.IsNullOrEmpty(repo.LastErrorCode) => BackupAttentionReason.RepositoryError,
                _ when repo.LastCheckOk == false => BackupAttentionReason.RepositoryCheckFailed,
                _ => null,
            };
            if (reason is { } r)
                items.Add(new(r, r == BackupAttentionReason.RepositoryKitPending ? StatusTone.Warning : StatusTone.Negative, repo.Id, repo.Name));
        }

        foreach (var job in jobs.Select(v => v.Job).Where(j => j.Enabled))
        {
            BackupAttentionReason? reason = job.LastStatus is BackupRunStatus.Failed or BackupRunStatus.Interrupted ? BackupAttentionReason.JobFailed
                : BackupSchedulerService.IsStale(job, nowUtc) ? BackupAttentionReason.JobOverdue
                : job.LastStatus == BackupRunStatus.SucceededWithWarnings ? BackupAttentionReason.JobWarnings
                : null;
            if (reason is { } r)
                items.Add(new(r, r == BackupAttentionReason.JobFailed ? StatusTone.Negative : StatusTone.Warning, job.Id, job.Name));
        }

        // Stable sort keeps the setup hints first among the warnings.
        return items.OrderBy(i => i.Tone == StatusTone.Negative ? 0 : 1)
            .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>Jobs as the overview lists them: problems, then warnings, then the rest, each by name; disabled jobs last.</summary>
    public static IReadOnlyList<BackupJobView> SortJobs(IReadOnlyList<BackupJobView> jobs, DateTime nowUtc)
    {
        var tones = Attention(jobs, null, canManageJobs: false, nowUtc).ToDictionary(i => i.Id!.Value, i => i.Tone);
        return jobs
            .OrderBy(v => !v.Job.Enabled ? 3 : !tones.TryGetValue(v.Job.Id, out var tone) ? 2 : tone == StatusTone.Negative ? 0 : 1)
            .ThenBy(v => v.Job.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}
