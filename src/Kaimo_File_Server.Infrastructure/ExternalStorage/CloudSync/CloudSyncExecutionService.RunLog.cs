using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Core.Services.CloudSync;
using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;

// Change history of each run (sync_runs / sync_run_items). Never awaited by the sync.
public sealed partial class CloudSyncExecutionService
{
    /// <summary>
    /// Starts the history of one run: the row is inserted as running by the recorder's
    /// background writer, so a crashed run stays visible. Also opens the run's log
    /// correlation (sync, connection, run id = history row id) until the run log is disposed.
    /// </summary>
    /// <param name="previousManifest">What the last run left on both sides, used to pair folder moves.</param>
    private RunLog StartRunLog(
        SyncDefinition definition,
        ShareDefinition share,
        StorageConnection connection,
        UserContext actor,
        SyncManifest? previousManifest,
        IReadOnlyCollection<SyncFailure>? failures,
        CancellationToken cancellationToken,
        bool hasItemDetails = true)
    {
        var runId = Guid.NewGuid();
        var syncName = SyncName(definition);
        var scope = logger?.BeginScope(LogCorrelation.For(LogCorrelation.Sync, definition.Id, syncName)
            .And(LogCorrelation.Connection, connection.Id, connection.Name)
            .WithRun(runId, definition.Mode.ToString().ToLowerInvariant()));
        logger?.LogInformation(LogEvents.SyncRunStarted, LogMessages.SyncRunStarted, syncName, definition.Mode,
            string.IsNullOrEmpty(definition.LocalPath) ? share.Name : $"{share.Name}/{definition.LocalPath}",
            connection.Name, definition.RemotePath);
        var finish = new RunFinish(logger, syncName, scope);
        if (syncRuns is null)
            return new RunLog(runId, null, failures, cancellationToken, finish);
        var run = new SyncRun
        {
            Id = runId,
            SyncDefinitionId = definition.Id,
            ActorUserId = actor.User.Id,
            StartedAtUtc = DateTime.UtcNow,
            DisplayName = definition.DisplayName,
            Mode = definition.Mode,
            LocalShareId = share.Id,
            LocalPath = definition.LocalPath,
            RemotePath = definition.RemotePath,
            ConnectionName = connection.Name,
            ProviderId = connection.ProviderId,
            HasItemDetails = hasItemDetails
        };
        return new RunLog(runId, new SyncRunRecorder(syncRuns, run, previousManifest, logger), failures, cancellationToken, finish);
    }

    private const string LoggedInRunKey = "Kaimo.LoggedInRun";

    /// <summary>Whether a failed run already logged this exception under its own correlation.</summary>
    internal static bool IsLoggedInRun(Exception exception) => exception.Data.Contains(LoggedInRunKey);

    internal static void MarkLoggedInRun(Exception exception) => exception.Data[LoggedInRunKey] = true;

    // Logged here and not by the job runner: only inside the run's correlation is the reason
    // found together with the other lines of the sync.
    private void LogRunFailure(SyncDefinition definition, Exception exception)
    {
        if (logger is null)
            return;
        logger.LogError(LogEvents.SyncRunFailed, exception, LogMessages.SyncRunFailed,
            SyncName(definition), ClassifyError(exception));
        MarkLoggedInRun(exception);
    }

    /// <summary>
    /// The outcome of one run, completed on dispose whatever the exit path. Without an explicit
    /// status the run failed, or was cancelled when the caller's token fired.
    /// </summary>
    private sealed class RunLog(
        Guid runId,
        SyncRunRecorder? recorder,
        IReadOnlyCollection<SyncFailure>? failures,
        CancellationToken cancellationToken,
        RunFinish finish) : IDisposable
    {
        public Guid RunId => runId;
        public SyncRunRecorder? Recorder => recorder;
        public SyncRunStatus? Status { get; set; }
        public string? ErrorCode { get; set; }

        // Fire and forget: the writer drains in the background; its task never faults.
        public void Dispose()
        {
            var status = Status ?? (cancellationToken.IsCancellationRequested ? SyncRunStatus.Cancelled : SyncRunStatus.Failed);
            _ = recorder?.CompleteAsync(status, ErrorCode, failures);
            finish.Log(status, recorder?.Totals() ?? default, failures?.Count ?? 0);
        }
    }

    /// <summary>Writes the run's finish line inside its correlation, then closes the correlation.</summary>
    private sealed class RunFinish(ILogger? logger, string syncName, IDisposable? scope)
    {
        private readonly long _startedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        public void Log(SyncRunStatus status,
            (int Created, int Changed, int Deleted, long BytesDownloaded, long BytesUploaded) totals, int failures)
        {
            logger?.LogInformation(LogEvents.SyncRunFinished, LogMessages.SyncRunFinished, syncName, status,
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds,
                totals.Created, totals.Changed, totals.Deleted, failures, totals.BytesDownloaded, totals.BytesUploaded);
            scope?.Dispose();
        }
    }
}
