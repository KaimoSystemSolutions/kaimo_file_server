using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Security.Management;

namespace Kaimo_File_Server.Web.Components.ViewModels;

public partial class ShareListViewModel
{
    // -- Toggle Share Enabled and Recycle Enabled and Share Hidden --

    public async Task<bool> ToggleShareEnabledAsync()
    {
        if (SelectedShare is not { } share) return false;

        if (!EnsureSelectedShareWritable())
            return false;

        // Enabling/disabling a share governs whether anyone can access it → ManageShareAccess.
        if (!await CanManageSelectedShareAsync(ManagementPermission.ManageShareAccess))
        { ShowOutcome(share, error: Resources.Web_Error_NoPermission); return false; }

        try
        {
            share.IsEnabled = !share.IsEnabled;
            await _shareRepo.UpdateAsync(share);

            _logger.LogInformation("Share '{ShareName}' {Status}",
                share.Name, share.IsEnabled ? "enabled" : "disabled");
            // The in-memory share (shared with the list) is already updated and saved;
            // no full reload needed. Setting the message only here avoids the banner
            // blinking off/on, which shifts the whole panel (visible flicker).
            ShowOutcome(share, success: share.IsEnabled
                ? Resources.Web_Share_Enabled
                : Resources.Web_Share_Disabled);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error changing the share status");
            ShowOutcome(share, error: Resources.Web_Error_ChangeStatusFailed);
            return false;
        }
    }

    public async Task<bool> ToggleRecycleEnabledAsync()
    {
        if (SelectedShare is not { } share) return false;

        if (!EnsureSelectedShareWritable())
            return false;

        // The recycle bin is a share feature setting → EditShareSettings.
        if (!await CanManageSelectedShareAsync(ManagementPermission.EditShareSettings))
        { ShowOutcome(share, error: Resources.Web_Error_NoPermission); return false; }

        try
        {
            share.IsRecycleEnabled = !share.IsRecycleEnabled;
            await _shareRepo.UpdateAsync(share);

            _logger.LogInformation("Recycle bin for share '{ShareName}' {Status}",
                share.Name, share.IsRecycleEnabled ? "enabled" : "disabled");
            ShowOutcome(share, success: share.IsRecycleEnabled
                ? Resources.Web_Share_RecycleEnabled
                : Resources.Web_Share_RecycleDisabled);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error changing the recycle bin status");
            ShowOutcome(share, error: Resources.Web_Error_ChangeStatusFailed);
            return false;
        }
    }

    // -- Recycle-bin limits --

    /// <summary>Global default size limit per recycle bin (0 = unlimited), shown for "inherit".</summary>
    public long GlobalRecycleMaxSizeBytes { get; private set; }

    public async Task<bool> SaveRecycleLimitsAsync(RecycleLimits limits)
    {
        if (SelectedShare is not { } share) return false;

        if (!EnsureSelectedShareWritable())
            return false;

        // Recycle-bin behavior is a share feature setting → EditShareSettings (like the toggle).
        if (!await CanManageSelectedShareAsync(ManagementPermission.EditShareSettings))
        { ShowOutcome(share, error: Resources.Web_Error_NoPermission); return false; }

        if (!limits.IsValid)
        {
            ShowOutcome(share, error: Text("Web_Recycle_Error_Invalid",
                "Invalid limits: the maximum size must be at least 1 MB and the retention 1 to 3650 days."));
            return false;
        }

        try
        {
            share.ApplyRecycleLimits(limits);
            await _shareRepo.UpdateAsync(share);

            _logger.LogInformation("Recycle-bin limits of share '{ShareName}' changed to {Limits}",
                share.Name, limits);
            ShowOutcome(share, success: Text("Web_Recycle_Saved", "Recycle bin limits saved."));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving the recycle-bin limits");
            ShowOutcome(share, error: Resources.Web_Error_ChangeStatusFailed);
            return false;
        }
    }

    private static string Text(string key, string fallback)
        => Resources.ResourceManager.GetString(key) ?? fallback;

    public async Task<bool> ToggleShareHiddenAsync()
    {
        if (SelectedShare is not { } share) return false;

        if (!EnsureSelectedShareWritable())
            return false;

        // Visibility (hidden = excluded from listings/ABE) is share-access control → ManageShareAccess.
        if (!await CanManageSelectedShareAsync(ManagementPermission.ManageShareAccess))
        { ShowOutcome(share, error: Resources.Web_Error_NoPermission); return false; }

        try
        {
            share.IsShareHidden = !share.IsShareHidden;
            await _shareRepo.UpdateAsync(share);

            _logger.LogInformation("Share '{ShareName}' visibility {Status}",
                share.Name, share.IsShareHidden ? "hidden" : "visible");
            ShowOutcome(share, success: share.IsShareHidden
                ? Resources.Web_Share_Enabled
                : Resources.Web_Share_Disabled);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error changing the share visibility");
            ShowOutcome(share, error: Resources.Web_Error_ChangeVisibilityFailed);
            return false;
        }
    }

    // -- Change department --

    /// <summary>
    /// Reassigns the selected share to <see cref="EditShareDepartmentId"/>. This is a
    /// pure DB field change (no filesystem move), so it needs no share lock or cloud
    /// lease. Explicit ACL entries are principal-keyed and untouched; what shifts is
    /// the department-default permission layer and which department-scoped admins may
    /// manage the share (see the confirm warning in ShareSettingsPanel).
    /// </summary>
    public async Task<bool> ChangeDepartmentAsync()
    {
        if (SelectedShare is not { } share) return false;
        var targetDepartmentId = EditShareDepartmentId;

        if (!EnsureSelectedShareWritable())
            return false;

        // Assigning the share's department is a share settings change → EditShareSettings.
        if (!await CanManageSelectedShareAsync(ManagementPermission.EditShareSettings))
        { ShowOutcome(share, error: Resources.Web_Error_NoPermission); return false; }

        if (targetDepartmentId == share.DepartmentId)
        {
            if (IsShown(share)) ShowDepartmentConfirm = false;
            ShowOutcome(share, success: Resources.Web_Share_DepartmentUnchanged);
            return true;
        }

        // The move takes the share away from its current department's admins, so — like the
        // department editor — it needs authority over that department, not just over the share.
        // Re-read: the loaded share may be stale.
        var currentDepartmentId = (await _shareRepo.GetByIdAsync(share.Id))?.DepartmentId
                                  ?? share.DepartmentId;
        if (!await _mgmtAuth.CanManageDepartmentAsync(
                _actorContext!, currentDepartmentId, ManagementPermission.EditShareSettings))
        { ShowOutcome(share, error: Resources.Web_Error_NoPermission); return false; }

        // The target decides which department admins manage the share from now on, so it must
        // exist and lie in the actor's EditShareSettings scope (Global needs global authority).
        if (_departmentRepo is null || await _departmentRepo.GetByIdAsync(targetDepartmentId) is null
            || !await _mgmtAuth.CanManageDepartmentAsync(
                _actorContext!, targetDepartmentId, ManagementPermission.EditShareSettings))
        { ShowOutcome(share, error: Resources.Web_Dept_NoPermissionInDept); return false; }

        try
        {
            share.DepartmentId = targetDepartmentId;
            await _shareRepo.UpdateAsync(share);

            _logger.LogInformation(
                "Share '{ShareName}' reassigned to department '{DepartmentId}'",
                share.Name, targetDepartmentId);

            if (IsShown(share)) ShowDepartmentConfirm = false;
            ShowOutcome(share, success: Resources.Web_Share_DepartmentChanged);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error changing the share department");
            ShowOutcome(share, error: Resources.Web_Error_ChangeStatusFailed);
            return false;
        }
    }
}
