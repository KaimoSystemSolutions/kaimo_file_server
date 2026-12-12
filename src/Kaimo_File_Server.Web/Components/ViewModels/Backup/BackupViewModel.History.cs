using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Infrastructure.Backup.Restic;

namespace Kaimo_File_Server.Web.Components.ViewModels.Backup;

public partial class BackupViewModel
{
    // ══════════════════════════════════════════
    //  Run history (overview day bars) and links to a single run
    // ══════════════════════════════════════════

    private ILookup<Guid, BackupRunSummary> _history = Array.Empty<BackupRunSummary>().ToLookup(r => r.JobId);

    private Guid? _linkedRunId;

    /// <summary>Queued and running runs at the last reload.</summary>
    private HashSet<Guid> _loadedRuns = [];

    /// <summary>The job's last days in the viewer's time zone.</summary>
    public IReadOnlyList<BackupDay> HistoryOf(BackupJob job, TimeZoneInfo displayZone)
    {
        var runs = _history[job.Id].Select(r => r with { Status = LiveStatus(r.Id, r.Status) }).ToList();
        return BackupJobHistory.Build(job, runs, time.GetUtcNow().UtcDateTime, time.LocalTimeZone, displayZone, schedulerRuns: !IsReadOnlyDemo);
    }

    /// <summary>The run's status right now; the loaded one lags behind the runner (queued → running).</summary>
    public BackupRunStatus StatusOf(BackupRun run) => LiveStatus(run.Id, run.Status);

    private BackupRunStatus LiveStatus(Guid runId, BackupRunStatus loaded)
        => loaded is BackupRunStatus.Queued or BackupRunStatus.Running && runner.Runs.FirstOrDefault(r => r.RunId == runId) is { } active
            ? active.IsRunning ? BackupRunStatus.Running : BackupRunStatus.Queued
            : loaded;

    /// <summary>
    /// Reloads when a run was queued or finished since the last reload: that changes job status,
    /// history and the activity list. Progress alone does not. A failed reload is repeated on the
    /// next runner event.
    /// </summary>
    public async Task ReloadIfRunsChangedAsync()
    {
        var loaded = _loadedRuns;
        if (loaded.SetEquals(ActiveRuns.Select(r => r.RunId)))
            return;
        try
        {
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Reloading the backup page after a run failed");
            _loadedRuns = loaded;
        }
    }

    /// <summary>Error code of the job's latest failed backup, or null.</summary>
    public string? LastErrorCode(Guid jobId)
        => _history[jobId].LastOrDefault(r => IsFailure(r.Status))?.ErrorCode
           // Older than the history: the activity list is newest first.
           ?? Runs.FirstOrDefault(r => r.JobId == jobId && r.Type == BackupRunType.Backup && IsFailure(r.Status))?.ErrorCode;

    // A cancelled run carries an error code too, but is not a failure.
    private static bool IsFailure(BackupRunStatus status) => status is BackupRunStatus.Failed or BackupRunStatus.Interrupted;

    /// <summary>Keeps the given run in <see cref="Runs"/> even if it is older than the activity list reaches.</summary>
    public async Task LinkRunAsync(Guid? runId)
    {
        if (_linkedRunId == runId)
            return;
        _linkedRunId = runId;
        if (_actor is null || runId is null)
            return;
        try
        {
            await LoadRunsAsync(_actor);
        }
        catch (Exception ex)
        {
            // The link stays set, so the next reload still brings the run.
            logger.LogError(ex, "Failed to load the linked backup run {RunId}", runId);
            ErrorMessage = R("Web_Settings_LoadFailed");
        }
    }

    private async Task LoadRunsAsync(UserContext actor)
    {
        var runs = await catalog.ListRunsAsync(actor);
        if (_linkedRunId is { } id && runs.All(r => r.Id != id) && await catalog.GetRunAsync(actor, id) is { } linked)
            runs = [.. runs, linked]; // newest first, and it is older than all listed ones
        Runs = runs;
    }

    private async Task LoadHistoryAsync(UserContext actor)
        // One extra day for the time zone and one for runs that waited in the queue.
        => _history = (await catalog.ListRunHistoryAsync(actor, time.GetUtcNow().UtcDateTime.AddDays(-BackupJobHistory.Days - 2)))
            .ToLookup(r => r.JobId);
}
