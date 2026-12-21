using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Core.Security.Demo;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Core.Services.Versioning;
using Kaimo_File_Server.Infrastructure.Backup;
using Kaimo_File_Server.Infrastructure.Backup.Restic;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Backup;

/// <summary>
/// Every run of the backup runner is findable in the log: one start and one finish line inside
/// a correlation of repository, job and run, and the finish line states the run's real outcome.
/// </summary>
public partial class ResticBackupDatabaseTests
{
    private static ScriptedRunner FailingCheckRunner() => new(command => command switch
    {
        "forget" => (0, ["[]"]),
        "snapshots" => (0, ["[]"]),
        "check" => (1, ["""{"message_type":"summary","num_errors":1}"""]),
        _ => (0, []),
    });

    [Fact]
    public async Task Maintenance_ReturnsTheWorstStepStatus()
    {
        var fixture = await MaintenanceFixtureAsync(FailingCheckRunner(), appendOnly: false);

        var status = await fixture.Executor.ExecuteAsync(fixture.Repo.Id, BackupRunTrigger.Manual, null, (_, _) => { }, CancellationToken.None);

        Assert.Equal(BackupRunStatus.Failed, status);
    }

    [Fact]
    public async Task Maintenance_AllStepsSucceeded_ReturnsSucceeded()
    {
        var fixture = await MaintenanceFixtureAsync(new ScriptedRunner(_ => (0, [])), appendOnly: true);

        var status = await fixture.Executor.ExecuteAsync(fixture.Repo.Id, BackupRunTrigger.Manual, null, (_, _) => { }, CancellationToken.None);

        Assert.Equal(BackupRunStatus.Succeeded, status);
    }

    [Fact]
    public async Task Maintenance_InactiveRepository_ReturnsNoStatus()
    {
        var fixture = await MaintenanceFixtureAsync(new ScriptedRunner(_ => (0, [])), appendOnly: true);
        await using (var db = NewContext())
        {
            (await db.BackupRepositories.SingleAsync(r => r.Id == fixture.Repo.Id)).State = BackupRepositoryState.Disabled;
            await db.SaveChangesAsync();
        }

        var status = await fixture.Executor.ExecuteAsync(fixture.Repo.Id, BackupRunTrigger.Manual, null, (_, _) => { }, CancellationToken.None);

        Assert.Null(status);
    }

    // The steps record their failures in their own rows and do not throw; the runner's finish
    // line must still say the maintenance failed, not that it completed.
    [Fact]
    public async Task Runner_MaintenanceRun_LogsStartAndFinishWithTheWorstStatusInsideTheRepositoryCorrelation()
    {
        var fixture = await MaintenanceFixtureAsync(FailingCheckRunner(), appendOnly: false);
        var logger = new ScopeRecordingLogger<BackupRunner>();
        using var runner = BackupRunnerFor(fixture, logger);
        await runner.StartAsync(CancellationToken.None);
        try
        {
            var runId = await runner.EnqueueMaintenanceAsync(fixture.Repo.Id, "Maintenance", BackupRunTrigger.Manual, null);
            var lines = await RunLinesAsync(logger);

            Assert.Equal("Backup run (maintenance) started for NAS.", lines[0].Message);
            Assert.StartsWith("Backup run (maintenance) for NAS finished as Failed after ", lines[1].Message);
            Assert.All(lines, line =>
            {
                var values = line.Correlation!.Values;
                Assert.Equal(LogCorrelation.Format(fixture.Repo.Id), values[LogCorrelation.BackupRepository]);
                Assert.Equal("NAS", values[LogCorrelation.NameKey(LogCorrelation.BackupRepository)]);
                Assert.Equal(LogCorrelation.Format(runId), values[LogCorrelation.Run]);
                Assert.Equal("maintenance", values[LogCorrelation.Operation]);
                Assert.False(values.ContainsKey(LogCorrelation.BackupJob));
            });
        }
        finally
        {
            await runner.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Runner_BackupRun_LogsStartAndFinishWithTheRecordedStatusInsideTheJobCorrelation()
    {
        var scripted = new ScriptedRunner(command => command switch
        {
            "backup" => (0, ["""{"message_type":"summary","snapshot_id":"s3","files_new":1}"""]),
            "forget" => (0, ["[]"]),
            "snapshots" => (0, ["[]"]),
            _ => (0, []),
        });
        var fixture = await MaintenanceFixtureAsync(scripted, appendOnly: false);
        var shareDir = Path.Combine(fixture.Root, "share");
        Directory.CreateDirectory(shareDir);
        Directory.CreateDirectory(Path.Combine(fixture.Root, "repo")); // free-space guard of local repositories
        await File.WriteAllTextAsync(Path.Combine(shareDir, "a.txt"), "a");
        Guid jobId;
        await using (var db = NewContext())
        {
            var share = new ShareDefinition("docs", shareDir);
            db.ShareDefinitions.Add(share);
            var job = await db.BackupJobs.SingleAsync(j => j.Name == "Nightly");
            db.BackupJobSources.Add(new BackupJobSource { JobId = job.Id, ShareId = share.Id });
            await db.SaveChangesAsync();
            jobId = job.Id;
        }
        var logger = new ScopeRecordingLogger<BackupRunner>();
        using var runner = BackupRunnerFor(fixture, logger);
        await runner.StartAsync(CancellationToken.None);
        try
        {
            var runId = await runner.EnqueueJobAsync(jobId, BackupRunTrigger.Manual, null);
            var lines = await RunLinesAsync(logger);

            Assert.Equal("Backup run (backup) started for Nightly.", lines[0].Message);
            Assert.StartsWith("Backup run (backup) for Nightly finished as Succeeded after ", lines[1].Message);
            Assert.All(lines, line =>
            {
                var values = line.Correlation!.Values;
                Assert.Equal(LogCorrelation.Format(fixture.Repo.Id), values[LogCorrelation.BackupRepository]);
                Assert.Equal(LogCorrelation.Format(jobId), values[LogCorrelation.BackupJob]);
                Assert.Equal("Nightly", values[LogCorrelation.NameKey(LogCorrelation.BackupJob)]);
                Assert.Equal(LogCorrelation.Format(runId), values[LogCorrelation.Run]);
                Assert.Equal("backup", values[LogCorrelation.Operation]);
            });
        }
        finally
        {
            await runner.StopAsync(CancellationToken.None);
        }
    }

    private BackupRunner BackupRunnerFor(MaintenanceFixture fixture, ScopeRecordingLogger<BackupRunner> logger)
        => new(DbFactory, fixture.Jobs,
            new BackupRestoreExecutor(DbFactory, fixture.Resolver, new ResticClient(Mock.Of<IProcessRunner>(), fixture.Config),
                Mock.Of<IFileVersionService>(), Mock.Of<IFileChangeLog>(), new ShareLockManager(), fixture.Config,
                TimeProvider.System, NullLogger<BackupRestoreExecutor>.Instance),
            fixture.Executor, fixture.Resolver, new DemoModeOptions(), TimeProvider.System, logger);

    /// <summary>Waits until the runner wrote the finish line, then returns the start and finish line.</summary>
    private static async Task<(string Message, LogCorrelation? Correlation)[]> RunLinesAsync(ScopeRecordingLogger<BackupRunner> logger)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            lock (logger.Entries)
            {
                var lines = logger.Entries
                    .Where(e => e.Message.StartsWith("Backup run (", StringComparison.Ordinal))
                    .Select(e => (e.Message, e.Correlation))
                    .ToArray();
                if (lines.Any(l => l.Message.Contains(" finished as ", StringComparison.Ordinal)))
                {
                    Assert.Equal(2, lines.Length);
                    return lines;
                }
            }
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The backup runner wrote no finish line.");
            await Task.Delay(20);
        }
    }
}
