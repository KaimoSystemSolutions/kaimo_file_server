using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;

namespace Kaimo_File_Server.Web.Components.ViewModels;

public sealed partial class ExternalStorageSyncViewModel
{
    // ══════════════════════════════════════════
    //  Full check of push syncs (local index verified against the remote)
    // ══════════════════════════════════════════

    /// <summary>
    /// The full-check state of a push sync for the detail view; <c>null</c> for pull and two-way,
    /// which list the remote on every run. An index stored for another local/remote pair (the
    /// folders were changed) counts as never checked: the next run ignores it and lists everything.
    /// A requested check keeps the last one shown and runs with the next run.
    /// </summary>
    public static PushFullCheckStatus? FullCheckStatus(ExternalStorageSyncListItem item)
    {
        var definition = item.Definition;
        if (definition.Mode != SyncMode.Push)
            return null;

        var settings = definition.AdvancedSettings;
        var header = SyncManifest.ReadPushHeader(item.Runtime?.LastSyncManifest);
        string target = CloudSyncExecutionService.PushTarget(
            definition.ConnectionId, definition.RemotePath, definition.LocalShareId, definition.LocalPath);
        DateTime? last = header.Target == target ? header.FullScanAtUtc : null;
        if (settings.PushComparison == PushComparisonMode.Full)
            return new PushFullCheckStatus(last, null, EveryRun: true);
        DateTime? next = header.FullScanRequestedAtUtc is null ? last + settings.ResolvePushVerifyInterval() : null;
        return new PushFullCheckStatus(last, next, EveryRun: false);
    }

    /// <summary>
    /// Makes the next run of a push sync list the remote completely, then queues that run like
    /// <see cref="RunAsync"/>. The request is stored with the sync (the index is marked as not
    /// trusted, written atomically so a finishing run cannot overwrite it). A run that is already
    /// going finishes as it started; the full check is queued to follow right after it.
    /// </summary>
    public async Task<Guid> RequestFullCheckAsync(Guid id)
    {
        await EnsureActorAsync();
        var definition = await syncDefinitions.GetAsync(id)
                         ?? throw new InvalidOperationException(Text(
                             "Web_ExternalStorage_SyncMissing", "The sync no longer exists."));
        await GetAuthorizedShareAsync(definition.LocalShareId, ManagementPermission.SyncManually);
        if (definition.Mode != SyncMode.Push)
            throw new InvalidOperationException(Text(
                "Web_CloudSync_FullCheck_PushOnly", "A full check is only available for push syncs."));

        // No readable manifest: the next run is a full one anyway, so it is left as it is.
        await syncDefinitions.UpdateManifestAsync(id, stored => SyncManifest.RequestFullScan(stored) ?? stored);

        return EnqueueRun(definition, followUp: true);
    }
}
