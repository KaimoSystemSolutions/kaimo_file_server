using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Services.CloudSync;

namespace Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;

// Change history of each run (sync_runs / sync_run_items). Never awaited by the sync.
public sealed partial class CloudSyncExecutionService
{
    /// <summary>
    /// Starts the history of one run: the row is inserted as running by the recorder's
    /// background writer, so a crashed run stays visible.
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
        if (syncRuns is null)
            return new RunLog(null, failures, cancellationToken);
        var run = new SyncRun
        {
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
        return new RunLog(new SyncRunRecorder(syncRuns, run, previousManifest, logger), failures, cancellationToken);
    }

    /// <summary>
    /// The outcome of one run, completed on dispose whatever the exit path. Without an explicit
    /// status the run failed, or was cancelled when the caller's token fired.
    /// </summary>
    private sealed class RunLog(
        SyncRunRecorder? recorder,
        IReadOnlyCollection<SyncFailure>? failures,
        CancellationToken cancellationToken) : IDisposable
    {
        public SyncRunRecorder? Recorder => recorder;
        public SyncRunStatus? Status { get; set; }
        public string? ErrorCode { get; set; }

        // Fire and forget: the writer drains in the background; its task never faults.
        public void Dispose() => _ = recorder?.CompleteAsync(
            Status ?? (cancellationToken.IsCancellationRequested ? SyncRunStatus.Cancelled : SyncRunStatus.Failed),
            ErrorCode,
            failures);
    }
}
