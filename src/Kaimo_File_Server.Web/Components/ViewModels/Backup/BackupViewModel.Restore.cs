using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Infrastructure.Backup.Restic;

namespace Kaimo_File_Server.Web.Components.ViewModels.Backup;

public partial class BackupViewModel
{
    // ══════════════════════════════════════════
    //  Restore
    // ══════════════════════════════════════════

    public IReadOnlyList<BackupRestoreShare> RestoreShares { get; private set; } = [];

    /// <summary>System, pool and foreign backup points (Global repository admins only).</summary>
    public IReadOnlyList<BackupServerPointView> ServerPoints { get; private set; } = [];

    /// <summary>The selected group of <see cref="ServerPoints"/> (by <see cref="BackupServerPointView.Source"/>).</summary>
    public string? ServerSource { get; private set; }

    /// <summary>Folder below which system and pool backup points are restored.</summary>
    public string ServerRestoreRoot => restoreExecutor.ServerRestoreRoot;

    public void SelectServerSource(string source)
    {
        ClearMessages();
        RestoreShare = null;
        ServerSource = source;
    }

    public Task<bool> RestoreServerPointAsync(BackupServerPointView point) => RunAsync(async actor =>
    {
        await catalog.EnqueueServerRestoreAsync(actor, point.RepositoryId, point.SnapshotId);
        await LoadRunsAsync(actor);
        SuccessMessage = R("Web_Backup_Restore_ServerStarted");
    });
    public BackupRestoreShare? RestoreShare { get; private set; }
    public IReadOnlyList<BackupPointView> BackupPoints { get; private set; } = [];
    public BackupPointView? BackupPoint { get; private set; }

    /// <summary>Share-relative folder shown in the backup-point browser ("" = share root).</summary>
    public string BrowseFolder { get; private set; } = string.Empty;
    public IReadOnlyList<BackupBrowseEntry> BrowseEntries { get; private set; } = [];
    public bool IsBrowsing { get; private set; }
    public HashSet<string> SelectedEntries { get; } = new(StringComparer.Ordinal);
    public (bool FromBackup, bool InPlace) RestoreRights { get; private set; }
    public IReadOnlyList<ShareDefinition> RestoreTargets { get; private set; } = [];
    public BackupRestoreForm RestoreForm { get; private set; } = new();

    /// <summary>Key of a backup point in the picker (snapshot ids are only unique per repository).</summary>
    public static string PointKey(BackupPointView point) => point.RepositoryId.ToString("N") + ":" + point.SnapshotId;

    /// <summary>
    /// "New folder" needs RestoreFromBackup and, on the home-folder share, a folder below the root:
    /// a new folder at the homes root would be no home and is refused by the server.
    /// </summary>
    public bool CanRestoreIntoNewFolder => RestoreRights.FromBackup && !(RestoreShare?.IsUserHomes == true && BrowseFolder.Length == 0);

    /// <summary>Nothing or everything selected: the restore takes the whole folder.</summary>
    public bool RestoresWholeFolder => SelectedEntries.Count == 0 || SelectedEntries.Count == BrowseEntries.Count;

    public Task<bool> SelectRestoreShareAsync(Guid shareId) => RunAsync(async actor =>
    {
        await LoadShareAsync(actor, shareId);
        await ShowPointAsync(actor, string.Empty);
    });

    public Task<bool> SelectBackupPointAsync(string key) => RunAsync(async actor =>
    {
        BackupPoint = BackupPoints.FirstOrDefault(p => PointKey(p) == key);
        await ShowPointAsync(actor, BrowseFolder);
    });

    /// <summary>Selects a share and its newest backup point without loading a view of it.</summary>
    private async Task LoadShareAsync(UserContext actor, Guid shareId)
    {
        RestoreShare = RestoreShares.FirstOrDefault(s => s.ShareId == shareId);
        ServerSource = null;
        BackupPoints = await catalog.ListBackupPointsAsync(actor, shareId);
        RestoreRights = await catalog.GetRestoreRightsAsync(actor, shareId);
        await LoadHomeLabelsAsync();
        BackupPoint = BackupPoints.FirstOrDefault();
        ClearPointViews(string.Empty);
    }

    /// <summary>Forgets what both views showed of the previous backup point.</summary>
    private void ClearPointViews(string folder)
    {
        Changes = null;
        _requestedBase = null;
        SelectedEntries.Clear();
        BrowseEntries = [];
        BrowseFolder = folder;
    }

    /// <summary>
    /// Loads the open view of a newly selected backup point; the other one loads when it opens.
    /// Both are cleared first, so a failure never leaves the previous point's result on screen.
    /// </summary>
    private Task ShowPointAsync(UserContext actor, string folder)
    {
        ClearPointViews(folder);
        return ShowChanges ? LoadChangesCoreAsync(actor, null) : BrowsePointAsync(actor, folder);
    }

    /// <summary>The same folder usually exists in the neighbouring backup point; falls back to the root.</summary>
    private async Task BrowsePointAsync(UserContext actor, string folder)
    {
        try { await BrowseCoreAsync(actor, folder); }
        catch (ResticException) when (folder.Length > 0) { await BrowseCoreAsync(actor, string.Empty); }
    }

    public Task<bool> OpenFolderAsync(string folder) => RunAsync(actor => BrowseCoreAsync(actor, ResolveTypedPath(folder)));

    private async Task BrowseCoreAsync(UserContext actor, string folder)
    {
        SelectedEntries.Clear();
        BrowseEntries = [];
        BrowseFolder = folder;
        if (BackupPoint is null)
            return;
        IsBrowsing = true;
        Changed?.Invoke();
        try
        {
            BrowseEntries = OrderByLabel(await catalog.BrowseAsync(actor, BackupPoint.RepositoryId, BackupPoint.SnapshotId, folder));
        }
        finally
        {
            IsBrowsing = false;
        }
    }

    public void ToggleEntry(string name)
    {
        if (!SelectedEntries.Remove(name))
            SelectedEntries.Add(name);
    }

    public void SelectAllEntries(bool selected)
    {
        SelectedEntries.Clear();
        if (selected)
            SelectedEntries.UnionWith(BrowseEntries.Select(e => e.Name));
    }

    /// <summary>Resets the dialog to the least invasive mode the actor may use.</summary>
    public Task<bool> PrepareRestoreAsync() => RunAsync(async actor =>
    {
        // "Another share" never offers the share being restored (that is "new folder").
        RestoreTargets = (await catalog.ListRestoreTargetSharesAsync(actor)).Where(s => s.Id != RestoreShare?.ShareId).ToList();
        RestoreForm = new BackupRestoreForm
        {
            Mode = CanRestoreIntoNewFolder || !RestoreRights.InPlace ? BackupRestoreMode.NewFolder : BackupRestoreMode.InPlace,
            TargetShareId = RestoreTargets.FirstOrDefault()?.Id ?? Guid.Empty,
        };
    });

    public Task<bool> StartRestoreAsync() => RunAsync(async actor =>
    {
        if (RestoreShare is null || BackupPoint is null)
            return;
        var form = RestoreForm;
        await catalog.EnqueueRestoreAsync(actor, new BackupRestoreRequest(
            BackupPoint.RepositoryId,
            BackupPoint.SnapshotId,
            RestoreShare.ShareId,
            BrowseFolder,
            RestoresWholeFolder ? [] : SelectedEntries.ToList(),
            form.Mode,
            form.Conflict,
            // Backed-up permissions are always restored onto created paths (the server enforces it too).
            true,
            form.Mode == BackupRestoreMode.OtherShare ? form.TargetShareId : null,
            form.Mode == BackupRestoreMode.OtherShare ? form.TargetFolder : null));
        await LoadRunsAsync(actor);
        SuccessMessage = R("Web_Backup_Restore_Started");
    });

    /// <summary>Single-use URL streaming one entry of the current folder (file raw, folder as ZIP).</summary>
    public string? CreateEntryDownloadUrl(string baseUri, string name)
        => BackupPoint is null ? null
            : CreateDownloadUrl(baseUri, BackupPoint, Kaimo_File_Server.Core.Helpers.ShareRelativePath.Combine(BrowseFolder, name));

    /// <summary>Single-use URL streaming one share-relative path of a backup point of the selected share.</summary>
    private string? CreateDownloadUrl(string baseUri, BackupPointView point, string path)
    {
        if (_actor is null || demo.ReadOnly || !RestoreRights.FromBackup)
            return null;
        var subject = Controllers.ResticDownloadController.DownloadSubject(point.RepositoryId, point.SnapshotId, path);
        return $"{baseUri.TrimEnd('/')}/api/file-backups/download?token={Uri.EscapeDataString(downloadTokens.Protect(subject, _actor.User.Id))}";
    }
}
