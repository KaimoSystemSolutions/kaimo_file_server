using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Services.CloudSync;
using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;

// Server times of uploaded files (SyncManifest.UploadTimes) that outlive an interrupted run.
public sealed partial class CloudSyncExecutionService
{
    /// <summary>
    /// Stores the upload times a cancelled or failed run got to. Not cancellable, because the run's
    /// own cancellation is the usual reason to be here; best-effort, so that it never hides why the
    /// run ended.
    /// </summary>
    // ponytail: a killed process stores nothing; save every few minutes during the run if that matters.
    private async Task KeepUploadTimesAsync(SyncDefinition definition, SyncManifest interrupted)
    {
        try
        {
            await syncDefinitions.UpdateManifestAsync(definition.Id,
                stored => SyncManifest.KeepUploadTimes(stored, interrupted), CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception,
                "The upload times of the interrupted sync {SyncName} could not be stored; its next run may download uploaded files again.",
                SyncName(definition));
        }
    }
}
