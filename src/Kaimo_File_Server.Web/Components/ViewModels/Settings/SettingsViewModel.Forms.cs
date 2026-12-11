using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Security.Credentials;
using Kaimo_File_Server.Web.Services.CloudAccess;
using Kaimo_File_Server.Web.Services.Ui;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>A settings tab backed by this view model that saves through the save banner.</summary>
public enum SettingsForm
{
    Region,
    ContextMenu,
    Security,
    Search,
    CloudAccess,
    Logging,
    Backup,
    Storage,
    HomeFolders,
}

/// <summary>
/// Unsaved-changes tracking for the tabs saved through the save banner: each tab compares its
/// working copy with the values last loaded or saved (<see cref="FormBaseline{T}"/>); Discard
/// restores them; a successful save makes the tab clean again. The tabs mark single fields with
/// <see cref="FormBaseline{T}.Mark"/>. The File services tab keeps its own per-field tracking
/// (SettingsViewModel.FileServiceChanges.cs).
/// </summary>
public partial class SettingsViewModel
{
    private FormBaseline<(string Language, string DateFormat, string TimeFormat, string TimeZone)>? _regionBaseline;
    private FormBaseline<(List<string> Order, List<string> Members)>? _contextMenuBaseline;
    private FormBaseline<PasswordPolicy>? _pwPolicyBaseline;
    private FormBaseline<int>? _sessionBaseline;
    private FormBaseline<(bool Elasticsearch, bool Local)>? _searchBaseline;
    private FormBaseline<CloudAccessRuntimeSettings>? _cloudAccessBaseline;
    private FormBaseline<string>? _loggingBaseline;
    private FormBaseline<Infrastructure.Backup.BackupSettings>? _backupBaseline;
    private FormBaseline<RecycleLimits>? _recycleGlobalBaseline;
    private FormBaseline<bool>? _homesEnabledBaseline;
    private FormBaseline<RecycleLimits?>? _homesRecycleBaseline;

    public FormBaseline<(string Language, string DateFormat, string TimeFormat, string TimeZone)> RegionBaseline => _regionBaseline ??= new(
        () => (SelectedLanguage, SelectedDateFormat, SelectedTimeFormat, SelectedTimeZone),
        v => (SelectedLanguage, SelectedDateFormat, SelectedTimeFormat, SelectedTimeZone) = v);

    // Membership is a set; sorted so the same cells in another order are no change.
    public FormBaseline<(List<string> Order, List<string> Members)> ContextMenuBaseline => _contextMenuBaseline ??= new(
        () => (_order.ToList(), _members.Order(StringComparer.Ordinal).ToList()),
        v =>
        {
            _order = v.Order;
            _members.Clear();
            _members.UnionWith(v.Members);
        });

    public FormBaseline<PasswordPolicy> PwPolicyBaseline => _pwPolicyBaseline ??= new(() => PwPolicy, v => PwPolicy = v);
    public FormBaseline<int> SessionBaseline => _sessionBaseline ??= new(() => SessionRevalidationSeconds, v => SessionRevalidationSeconds = v);

    // One switch per engine, as on screen: the engine that is switched off gets the red mark.
    public FormBaseline<(bool Elasticsearch, bool Local)> SearchBaseline => _searchBaseline ??= new(
        () => (SearchEsEnabled, SearchLocalEnabled),
        v => SearchEngineSelected = v.Elasticsearch ? Core.Services.Search.SearchEngine.Elasticsearch
            : v.Local ? Core.Services.Search.SearchEngine.Local
            : Core.Services.Search.SearchEngine.Filename);

    public FormBaseline<CloudAccessRuntimeSettings> CloudAccessBaseline => _cloudAccessBaseline ??= new(() => CloudAccessSettings, v => CloudAccessSettings = v);
    public FormBaseline<string> LoggingBaseline => _loggingBaseline ??= new(() => LogLevel, v => LogLevel = v);
    public FormBaseline<Infrastructure.Backup.BackupSettings> BackupBaseline => _backupBaseline ??= new(() => BackupSettings, v => BackupSettings = v);
    public FormBaseline<RecycleLimits> RecycleGlobalBaseline => _recycleGlobalBaseline ??= new(() => RecycleGlobalLimits, v => RecycleGlobalLimits = v);
    public FormBaseline<bool> HomesEnabledBaseline => _homesEnabledBaseline ??= new(() => HomesEnabled, v => HomesEnabled = v);
    public FormBaseline<RecycleLimits?> HomesRecycleBaseline => _homesRecycleBaseline ??= new(() => HomesRecycleLimits, v => HomesRecycleLimits = v);

    private IEnumerable<IFormBaseline> BaselinesOf(SettingsForm form) => form switch
    {
        SettingsForm.Region => [RegionBaseline],
        SettingsForm.ContextMenu => [ContextMenuBaseline],
        SettingsForm.Security => [PwPolicyBaseline, SessionBaseline],
        SettingsForm.Search => [SearchBaseline],
        SettingsForm.CloudAccess => [CloudAccessBaseline],
        SettingsForm.Logging => [LoggingBaseline],
        SettingsForm.Backup => [BackupBaseline],
        SettingsForm.Storage => [RecycleGlobalBaseline],
        SettingsForm.HomeFolders => [HomesEnabledBaseline, HomesRecycleBaseline],
        _ => throw new ArgumentOutOfRangeException(nameof(form), form, null),
    };

    /// <summary>The tab differs from the stored state.</summary>
    public bool IsFormDirty(SettingsForm form) => BaselinesOf(form).Any(b => b.IsDirty);

    /// <summary>Saving would switch something off (a red mark on the tab, explained in the banner).</summary>
    public bool HasSwitchedOff(SettingsForm form) => form == SettingsForm.ContextMenu
        ? ContextMenuBaseline.Saved.Members?.Any(key => !_members.Contains(key)) == true
        : BaselinesOf(form).Any(b => b.HasSwitchedOff);

    /// <summary>Restores the tab's stored state.</summary>
    public void DiscardForm(SettingsForm form)
    {
        foreach (var baseline in BaselinesOf(form)) baseline.Discard();
    }

    /// <summary>
    /// Saves the tab's changed parts (each reports its own toast); afterwards whatever was saved
    /// is the new stored state. A failed part stays unsaved, the user's input is kept.
    /// </summary>
    /// <returns>True when everything was saved.</returns>
    public async Task<bool> SaveFormAsync(SettingsForm form)
    {
        return form switch
        {
            SettingsForm.Region => await SaveIfDirty(RegionBaseline, SaveRegionAsync),
            SettingsForm.ContextMenu => await SaveIfDirty(ContextMenuBaseline, SaveContextMenuAsync),
            // Both parts are tried, so a failing one does not block the other.
            SettingsForm.Security => await SaveIfDirty(PwPolicyBaseline, SavePasswordPolicyAsync)
                                     & await SaveIfDirty(SessionBaseline, SaveSessionSecurityAsync),
            SettingsForm.Search => await SaveIfDirty(SearchBaseline, SaveSearchAsync),
            SettingsForm.CloudAccess => await SaveIfDirty(CloudAccessBaseline, SaveCloudAccessSettingsAsync),
            SettingsForm.Logging => await SaveIfDirty(LoggingBaseline, SaveLoggingAsync),
            SettingsForm.Backup => await SaveIfDirty(BackupBaseline, SaveBackupAsync),
            SettingsForm.Storage => await SaveIfDirty(RecycleGlobalBaseline, () => SaveRecycleGlobalMaxSizeAsync(RecycleGlobalLimits.MaxSizeBytes)),
            SettingsForm.HomeFolders => await SaveIfDirty(HomesEnabledBaseline, () => SetHomesEnabledAsync(HomesEnabled))
                                        & await SaveIfDirty(HomesRecycleBaseline, () => SaveHomesRecycleLimitsAsync(HomesRecycleLimits!)),
            _ => throw new ArgumentOutOfRangeException(nameof(form), form, null),
        };
    }

    private static async Task<bool> SaveIfDirty(IFormBaseline baseline, Func<Task<bool>> save)
    {
        if (!baseline.IsDirty) return true;
        if (!await save()) return false;
        // The save may normalize values (clamping, folding); the result is what is stored.
        baseline.MarkSaved();
        return true;
    }

    /// <summary>Takes the freshly loaded values of the general settings tabs as their stored state.</summary>
    private void MarkSettingsFormsSaved()
    {
        RegionBaseline.MarkSaved();
        ContextMenuBaseline.MarkSaved();
        PwPolicyBaseline.MarkSaved();
        SessionBaseline.MarkSaved();
        CloudAccessBaseline.MarkSaved();
        LoggingBaseline.MarkSaved();
    }
}
