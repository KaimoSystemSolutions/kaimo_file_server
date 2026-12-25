using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.CloudSync;

namespace Kaimo_File_Server.Web.Components.ViewModels;

public partial class ShareListViewModel
{
    // -- Delete --

    public async Task<bool> DeleteShareAsync()
    {
        if (IsDeleting) return false;
        if (SelectedShare is not { } share) return false;

        EditErrorMessage = null;

        if (!EnsureSelectedShareWritable())
            return false;

        // Server-side authorization: the razor hides the button when the actor
        // cannot manage this share, but the view-model method must guard too —
        // it enforces the specific DeleteShares right AND the department scope.
        IsDeleting = true;
        try
        {
            if (!await CanManageSelectedShareAsync(ManagementPermission.DeleteShares))
            { ShowOutcome(share, error: Resources.Web_Error_NoPermission); return false; }

            var cloudOperation = await TryBeginCloudSafeShareMutationAsync(
                share.Id);
            if (!cloudOperation.Acquired)
            {
                ShowOutcome(share, error: Resources.Web_Error_ShareInUse);
                return false;
            }
            await using var cloudOperationLease = cloudOperation.Lease;
            var name = share.Name;
            // Delete share-scoped lifecycle data before dropping the definition;
            // version cleanup also reclaims blobs that are no longer referenced.
            if (_versionService != null)
                await _versionService.DeleteShareAsync(share.Id);
            await _aclService.DeleteShareMetadataAsync(share.Id);
            await _shareRepo.DeleteAsync(share.Id);
            _lockManager.RemoveLock(name);

            _logger.LogInformation("Share '{ShareName}' deleted", name);

            if (IsShown(share)) DeselectShare();
            await LoadAsync();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting the share");
            ShowOutcome(share, error: Resources.Web_Error_DeleteFailed);
            return false;
        }
        finally
        {
            IsDeleting = false;
        }
    }

    public async Task DisconnectCurrentShareFromCloud()
    {
        if (SelectedShare is not { } share)
            return;

        EditErrorMessage = null;
        if (!EnsureSelectedShareWritable())
            return;

        var cloudOperation = await TryBeginCloudSafeShareMutationAsync(
            share.Id);
        if (!cloudOperation.Acquired)
        {
            ShowOutcome(share, error: Resources.Web_Error_ShareInUse);
            return;
        }
        await using var cloudOperationLease = cloudOperation.Lease;

        share.CloudConnection?.Dispose();
        share.CloudSettings = new CloudSettings(new Dictionary<string, SyncedFolder>());
        share.CloudConnection = null;
        await _shareRepo.UpdateAsync(share);
    }

    private async Task<(bool Acquired, ICloudSyncOperationLease? Lease)>
        TryBeginCloudSafeShareMutationAsync(Guid shareId)
    {
        if (_cloudSyncOperations is null)
            return (true, null);

        var lease = await _cloudSyncOperations.TryBeginShareMutationAsync(
            shareId);
        return (lease is not null, lease);
    }
}
