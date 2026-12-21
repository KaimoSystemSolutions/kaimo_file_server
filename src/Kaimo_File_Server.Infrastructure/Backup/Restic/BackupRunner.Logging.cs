using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Core.Logging;
using Microsoft.EntityFrameworkCore;

namespace Kaimo_File_Server.Infrastructure.Backup.Restic;

// Helpers for a run's log correlation and its start/finish lines, so every line of a run is findable by repository, job and run.
public sealed partial class BackupRunner
{
    // Job name, else repository name, else repository id: what an operator searches for.
    private static string LogTarget(LogCorrelation correlation)
        => correlation.Values.GetValueOrDefault(LogCorrelation.NameKey(LogCorrelation.BackupJob))
           ?? correlation.Values.GetValueOrDefault(LogCorrelation.NameKey(LogCorrelation.BackupRepository))
           ?? correlation.Values[LogCorrelation.BackupRepository];

    /// <summary>
    /// The run's outcome for its finish line, always a <see cref="BackupRunStatus"/> name: the stored
    /// row status of backup and restore runs, the worst step of a maintenance run, "Skipped" for a
    /// maintenance of an inactive repository.
    /// </summary>
    private async Task<string> FinishStatusAsync(RunState state, BackupRunStatus? outcome)
        => state.IsMaintenance
            ? outcome?.ToString() ?? "Skipped"
            : await RecordedStatusAsync(state.RunId) ?? outcome?.ToString() ?? "Skipped";

    /// <summary>The status the executor stored for a backup or restore run (its id is the row id).</summary>
    private async Task<string?> RecordedStatusAsync(Guid runId)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var status = await db.BackupRuns.AsNoTracking()
                .Where(r => r.Id == runId)
                .Select(r => (BackupRunStatus?)r.Status)
                .FirstOrDefaultAsync();
            return status?.ToString();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Tags every log line of a run with repository, job and run. The run id is the
    /// <c>backup_runs</c> row of backup and restore runs; a maintenance run writes its own rows
    /// per operation, so there it is the queue id shared by all of them. One small name lookup
    /// per run keeps the log searchable by repository name; ids alone if it fails.
    /// </summary>
    private async Task<LogCorrelation> LogCorrelationAsync(RunState state)
    {
        string? repositoryName = null;
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            repositoryName = await db.BackupRepositories.AsNoTracking()
                .Where(r => r.Id == state.LogRepositoryId)
                .Select(r => r.Name)
                .FirstOrDefaultAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Names are a convenience; the ids below still correlate the run.
        }

        var correlation = LogCorrelation.For(LogCorrelation.BackupRepository, state.LogRepositoryId, repositoryName);
        if (state.JobId != Guid.Empty)
            correlation = correlation.And(LogCorrelation.BackupJob, state.JobId, state.Title);
        return correlation.WithRun(state.RunId,
            state.IsRestore ? "restore" : state.IsMaintenance ? "maintenance" : "backup");
    }
}
