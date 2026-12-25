using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Web.Helpers;
using Kaimo_File_Server.Infrastructure.Services.Pools;

namespace Kaimo_File_Server.Web.Components.ViewModels;

public partial class ShareListViewModel
{
    // -- Rename (mit Lock) --

    public async Task<bool> RenameShareAsync()
    {
        if (IsRenaming) return false;
        if (SelectedShare is not { } share) return false;

        EditErrorMessage = null;
        EditSuccessMessage = null;

        if (!EnsureSelectedShareWritable())
            return false;

        var newName = EditShareName.Trim();
        var oldName = share.Name;
        IsRenaming = true;
        try
        {
            // Server-side authorization guard (see DeleteShareAsync).
            if (!await CanManageSelectedShareAsync(ManagementPermission.EditShareSettings))
            { ShowOutcome(share, error: Resources.Web_Error_NoPermission); return false; }

            if (newName == oldName)
            { ShowOutcome(share, error: Resources.Web_Rename_Unchanged); return false; }

            if (!ValidateShareName(newName, out var error))
            { ShowOutcome(share, error: error); return false; }

            var existingNew = await _shareRepo.GetByNameAsync(newName);
            if (existingNew is not null)
            { ShowOutcome(share, error: Resources.Web_Error_ShareExists); return false; }

            var shareLock = _lockManager.GetLock(oldName);

            // Lock holen – wartet bis alle laufenden Ops fertig sind
            if (!await shareLock.WaitAsync(TimeSpan.FromSeconds(30)))
            {
                ShowOutcome(share, error: Resources.Web_Error_ShareInUse);
                return false;
            }

            try
            {
                var cloudOperation = await TryBeginCloudSafeShareMutationAsync(
                    share.Id);
                if (!cloudOperation.Acquired)
                {
                    ShowOutcome(share, error: Resources.Web_Error_ShareInUse);
                    return false;
                }
                await using var cloudOperationLease = cloudOperation.Lease;
                // The persisted share path is the source of truth. Keep the
                // current pool and only replace the final directory component.
                var oldFullPath = Path.GetFullPath(share.Path);
                var parentPath = Path.GetDirectoryName(oldFullPath)
                    ?? throw new InvalidOperationException("Share path has no parent directory.");
                var newFullPath = Path.Combine(parentPath, newName);

                if (!PathComparer.Equals(oldFullPath, newFullPath)
                    && (Directory.Exists(newFullPath) || File.Exists(newFullPath)))
                    throw new IOException($"Destination '{newFullPath}' already exists.");

                var directoryMoved = Directory.Exists(oldFullPath)
                    && !PathComparer.Equals(oldFullPath, newFullPath);
                if (directoryMoved)
                    Directory.Move(oldFullPath, newFullPath);

                // 2. ShareDefinition in DB updaten. If persistence fails, put
                // the directory back so the old persisted path remains valid.
                try
                {
                    await _shareRepo.UpdateLocationAsync(
                        share.Id, newName, newFullPath);
                    share.Name = newName;
                    share.Path = newFullPath;
                }
                catch
                {
                    share.Name = oldName;
                    share.Path = oldFullPath;
                    if (directoryMoved && Directory.Exists(newFullPath))
                        Directory.Move(newFullPath, oldFullPath);
                    throw;
                }

                if (_searchService is not null
                    && !PathComparer.Equals(oldFullPath, newFullPath))
                {
                    try
                    {
                        await _searchService.onDirectoryRenamed(oldFullPath, newFullPath);
                    }
                    catch (Exception searchEx)
                    {
                        _logger.LogWarning(searchEx,
                            "Share '{ShareName}' renamed, but its search index could not be updated",
                            newName);
                    }
                }

                // 4. Lock-Key umbenennen
                _lockManager.RenameLock(oldName, newName);

                _logger.LogInformation("Share '{OldName}' renamed to '{NewName}'", oldName, newName);

                ShowOutcome(share, success: string.Format(Resources.Web_Share_RenamedTo, newName));
                if (IsShown(share))
                    EditShareName = newName;
                await LoadAsync();

                // Show the fresh data, unless another share was selected meanwhile.
                var updated = Shares.FirstOrDefault(s => s.Id == share.Id);
                if (updated is not null && IsShown(share))
                {
                    SelectedShare = updated;
                    EditSharePoolPath = Path.GetDirectoryName(
                        Path.GetFullPath(updated.Path)) ?? EditSharePoolPath;
                }

                return true;
            }
            finally
            {
                shareLock.Release();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error renaming share '{OldName}' -> '{NewName}'", oldName, newName);
            ShowOutcome(share, error: Resources.Web_Error_RenameFailedCheckLogs);
            return false;
        }
        finally
        {
            IsRenaming = false;
        }
    }

    // -- Change storage pool --

    public async Task<bool> ChangeStoragePoolAsync()
    {
        if (IsMovingPool) return false;
        if (SelectedShare is not { } share) return false;

        EditErrorMessage = null;
        EditSuccessMessage = null;

        if (!EnsureSelectedShareWritable())
            return false;

        var targetPoolPath = GetConfiguredPoolPath(EditSharePoolPath);
        IsMovingPool = true;
        try
        {
            if (!await CanManageSelectedShareAsync(ManagementPermission.EditShareSettings))
            {
                ShowOutcome(share, error: Resources.Web_Error_NoPermission);
                return false;
            }

            if (targetPoolPath is null)
            {
                ShowOutcome(share, error: Resources.Web_Error_StoragePoolRequired);
                return false;
            }

            var outcome = await _poolMove.MoveAsync(share, targetPoolPath);
            if (outcome.Result == SharePoolMoveResult.Unchanged)
            {
                ShowOutcome(share, success: Resources.Web_Share_StoragePoolUnchanged);
                return true;
            }
            if (outcome.Result != SharePoolMoveResult.Moved)
            {
                ShowOutcome(share, error: PoolMoveMessages.ErrorFor(outcome));
                return false;
            }

            ShowOutcome(share, success: string.Format(
                Resources.Web_Share_StoragePoolChanged,
                StoragePools.First(p => PathComparer.Equals(
                    Path.GetFullPath(p.Path), Path.GetFullPath(targetPoolPath))).Name));

            await LoadAsync();
            var updated = Shares.FirstOrDefault(s => s.Id == share.Id);
            if (updated is not null && IsShown(share))
            {
                SelectedShare = updated;
                EditSharePoolPath = targetPoolPath;
            }

            return true;
        }
        finally
        {
            IsMovingPool = false;
        }
    }
}
