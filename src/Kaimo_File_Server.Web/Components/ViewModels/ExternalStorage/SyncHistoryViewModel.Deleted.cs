using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>Deleted syncs and the history retention; both need global SyncAdmin.</summary>
public sealed partial class SyncHistoryViewModel
{
    public IReadOnlyList<DeletedSyncEntry> DeletedSyncs { get; private set; } = [];

    /// <summary>Days the per-file details are kept; 0 = forever.</summary>
    public int ItemRetentionDays { get; set; } = SyncRunJanitor.DefaultItemRetentionDays;

    /// <summary>Days the run summaries are kept; 0 = forever.</summary>
    public int RunRetentionDays { get; set; } = SyncRunJanitor.DefaultRunRetentionDays;

    public string? SuccessMessage { get; private set; }

    public async Task LoadDeletedAsync()
    {
        IsLoading = true;
        IsDenied = false;
        ErrorMessage = null;
        try
        {
            var actor = await GetActorAsync();
            if (actor is null || !await managementAuth.HasGlobalPermissionAsync(actor, ManagementPermission.SyncAdmin))
            {
                IsDenied = true;
                DeletedSyncs = [];
                return;
            }

            ItemRetentionDays = await config.GetAsync(SyncRunJanitor.ItemRetentionDaysConfigKey, SyncRunJanitor.DefaultItemRetentionDays);
            RunRetentionDays = await config.GetAsync(SyncRunJanitor.RunRetentionDaysConfigKey, SyncRunJanitor.DefaultRunRetentionDays);
            var records = await runs.ListDeletedSyncsAsync();
            var names = records.Any(record => record.ActorUserId is not null)
                ? (await users.GetAllAsync()).ToDictionary(user => user.Id, user => user.Name)
                : [];
            DeletedSyncs = records
                .Select(record => new DeletedSyncEntry(
                    record,
                    record.ActorUserId is { } id ? names.GetValueOrDefault(id) : null))
                .ToArray();
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Unable to load the deleted syncs");
            ErrorMessage = Text("Web_SyncHistory_LoadFailed");
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task<bool> SaveRetentionAsync()
    {
        ErrorMessage = null;
        SuccessMessage = null;
        if (IsDenied)
            return false;
        if (!IsValidRetention(ItemRetentionDays) || !IsValidRetention(RunRetentionDays))
        {
            ErrorMessage = string.Format(Text("Web_SyncHistory_Retention_Invalid"), SyncRunJanitor.MaxRetentionDays);
            return false;
        }

        try
        {
            // Checked again here: the page may have rendered after a failed permission lookup.
            var actor = await GetActorAsync();
            if (actor is null || !await managementAuth.HasGlobalPermissionAsync(actor, ManagementPermission.SyncAdmin))
            {
                IsDenied = true;
                return false;
            }

            await config.SetAsync(SyncRunJanitor.ItemRetentionDaysConfigKey, ItemRetentionDays);
            await config.SetAsync(SyncRunJanitor.RunRetentionDaysConfigKey, RunRetentionDays);
            logger.LogInformation("Sync history retention set to {Items} days (details) and {Runs} days (runs)",
                ItemRetentionDays, RunRetentionDays);
            SuccessMessage = Text("Web_SyncHistory_Retention_Saved");
            return true;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Saving the sync history retention failed");
            ErrorMessage = Text("Web_SyncHistory_Retention_SaveFailed");
            return false;
        }
    }

    private static bool IsValidRetention(int days) => days is >= 0 and <= SyncRunJanitor.MaxRetentionDays;
}
