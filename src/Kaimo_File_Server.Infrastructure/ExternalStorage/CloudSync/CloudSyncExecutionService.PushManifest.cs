using Kaimo_File_Server.Core.Services.CloudSync;

namespace Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;

// The push index a run leaves behind, written atomically against "Run full check".
public sealed partial class CloudSyncExecutionService
{
    /// <summary>
    /// The local/remote pair a push index describes (see <see cref="SyncManifest.Target"/>): an
    /// index stored for another pair is never trusted. Also lets the detail view tell whether the
    /// stored index still belongs to the sync as it is configured now.
    /// </summary>
    public static string PushTarget(Guid connectionId, string? remotePath, Guid shareId, string localPath)
        => $"{connectionId:D}|{NormalizeRemotePath(remotePath)}|{shareId:D}|{CloudSyncPaths.Normalize(localPath)}";

    /// <summary>
    /// Stores the index of a finished push run. A run without a usable index listed the remote,
    /// so it restarts the full-check interval; an indexed run keeps the previous scan time. A full
    /// check requested while the run was going (a request newer than the one the run started
    /// with) stays requested for the next run; the one the run started with is served by it. The
    /// update applies to the manifest as stored at the moment of the write, so a request made at
    /// any point of the run is never overwritten.
    /// </summary>
    /// <param name="requestAtStartUtc">The full-check request stored when the run started.</param>
    /// <param name="usedIndex">The index the run trusted; <c>null</c> when it listed the remote.</param>
    private Task SavePushManifestAsync(
        Guid syncDefinitionId,
        SyncManifest newManifest,
        string pushTarget,
        DateTime? requestAtStartUtc,
        SyncManifest? usedIndex,
        DateTime runStartedUtc,
        CancellationToken cancellationToken)
    {
        newManifest.Target = pushTarget;
        newManifest.FullScanAtUtc = usedIndex?.FullScanAtUtc ?? runStartedUtc;
        return syncDefinitions.UpdateManifestAsync(syncDefinitionId, stored =>
        {
            DateTime? request = SyncManifest.ReadPushHeader(stored).FullScanRequestedAtUtc;
            newManifest.FullScanRequestedAtUtc = request is not null && request != requestAtStartUtc ? request : null;
            return newManifest.Serialize();
        }, cancellationToken);
    }
}
