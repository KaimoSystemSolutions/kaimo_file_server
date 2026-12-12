using Xunit;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Moq;

namespace Kaimo_File_Server.Infrastructure.Tests.Backup;

/// <summary>The run history behind the overview's day bars, and opening a single run by id.</summary>
public partial class ResticBackupDatabaseTests
{
    private static readonly DateTime HistoryNow = new(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);

    private void UnrestrictedAdmin()
    {
        _auth.Setup(a => a.HasGlobalPermissionAsync(It.IsAny<UserContext>(), It.IsAny<ManagementPermission>())).ReturnsAsync(true);
        _auth.Setup(a => a.GetAuthorizedShareIdsAsync(It.IsAny<UserContext>(), It.IsAny<ManagementPermission>()))
            .ReturnsAsync(AuthorizedScopeResult.Unrestricted());
    }

    private async Task<BackupJob> AddJobAsync(BackupRepository repo, ShareDefinition share, string name)
    {
        var job = new BackupJob { Name = name, RepositoryId = repo.Id, Sources = [new BackupJobSource { ShareId = share.Id }] };
        await using var db = NewContext();
        db.BackupJobs.Add(job);
        await db.SaveChangesAsync();
        return job;
    }

    private async Task<BackupRun> AddRunAsync(BackupRepository repo, Guid? jobId, DateTime queued,
        BackupRunType type = BackupRunType.Backup, BackupRunStatus status = BackupRunStatus.Succeeded)
    {
        var run = new BackupRun
        {
            RepositoryId = repo.Id, JobId = jobId, Type = type, Status = status, Trigger = BackupRunTrigger.Scheduled,
            QueuedAtUtc = queued, StartedAtUtc = queued.AddSeconds(5), FinishedAtUtc = queued.AddMinutes(4),
            BytesAdded = 1234, WarningCount = 2, ErrorCode = status == BackupRunStatus.Failed ? "unreachable" : null,
            LogExcerpt = "long log",
        };
        await using var db = NewContext();
        db.BackupRuns.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    [Fact]
    public async Task RunHistory_HoldsOnlyBackupsOfJobsSinceTheGivenTime_OldestFirst()
    {
        var (_, _, share, _, repo) = await SeedAsync(releaseToParent: false);
        var job = await AddJobAsync(repo, share, "Nightly");
        var late = await AddRunAsync(repo, job.Id, HistoryNow.AddDays(-1), status: BackupRunStatus.Failed);
        var early = await AddRunAsync(repo, job.Id, HistoryNow.AddDays(-3));
        await AddRunAsync(repo, job.Id, HistoryNow.AddDays(-20));                              // too old
        await AddRunAsync(repo, job.Id, HistoryNow.AddDays(-1), BackupRunType.Forget);          // retention of the same job
        await AddRunAsync(repo, null, HistoryNow.AddDays(-1), BackupRunType.Check);
        UnrestrictedAdmin();

        var history = await Catalog().ListRunHistoryAsync(Actor, HistoryNow.AddDays(-15));

        Assert.Equal([early.Id, late.Id], history.Select(r => r.Id));
        var failed = history[1];
        Assert.Equal((job.Id, BackupRunStatus.Failed, BackupRunTrigger.Scheduled), (failed.JobId, failed.Status, failed.Trigger));
        Assert.Equal((1234L, 2, "unreachable"), (failed.BytesAdded, failed.WarningCount, failed.ErrorCode));
        Assert.Equal(late.StartedAtUtc, failed.StartedAtUtc);
        Assert.Equal(late.FinishedAtUtc, failed.FinishedAtUtc);
    }

    [Fact]
    public async Task RunHistory_IsNotCappedLikeTheActivityList()
    {
        var (_, _, share, _, repo) = await SeedAsync(releaseToParent: false);
        var job = await AddJobAsync(repo, share, "Hourly");
        await using (var db = NewContext())
        {
            for (var i = 0; i < 250; i++)
                db.BackupRuns.Add(new BackupRun { RepositoryId = repo.Id, JobId = job.Id, Type = BackupRunType.Backup, QueuedAtUtc = HistoryNow.AddHours(-i) });
            await db.SaveChangesAsync();
        }
        UnrestrictedAdmin();

        Assert.Equal(250, (await Catalog().ListRunHistoryAsync(Actor, HistoryNow.AddDays(-15))).Count);
    }

    [Fact]
    public async Task ScopedAdmin_SeesHistoryAndSingleRunsOfVisibleJobsOnly()
    {
        var (_, _, share, otherShare, repo) = await SeedAsync(releaseToParent: true);
        var mine = await AddRunAsync(repo, (await AddJobAsync(repo, share, "Mine")).Id, HistoryNow);
        var foreign = await AddRunAsync(repo, (await AddJobAsync(repo, otherShare, "Sales")).Id, HistoryNow);
        ScopedJobAdmin(share.Id);

        Assert.Equal([mine.Id], (await Catalog().ListRunHistoryAsync(Actor, HistoryNow.AddDays(-1))).Select(r => r.Id));
        Assert.Equal(mine.Id, (await Catalog().GetRunAsync(Actor, mine.Id))?.Id);
        Assert.Null(await Catalog().GetRunAsync(Actor, foreign.Id));
        Assert.Null(await Catalog().GetRunAsync(Actor, Guid.NewGuid()));
    }

    [Fact]
    public async Task WithoutBackupRights_NoHistoryAndNoRun()
    {
        var (_, _, share, _, repo) = await SeedAsync(releaseToParent: true);
        var run = await AddRunAsync(repo, (await AddJobAsync(repo, share, "Nightly")).Id, HistoryNow);

        Assert.Empty(await Catalog().ListRunHistoryAsync(Actor, HistoryNow.AddDays(-1)));
        Assert.Null(await Catalog().GetRunAsync(Actor, run.Id));
    }
}
