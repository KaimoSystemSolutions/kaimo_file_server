using Kaimo_File_Server.Web.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;

namespace Kaimo_File_Server.Web.Components.Pages.Settings;

public partial class Settings
{
    private static string R(string key)
        => Kaimo_File_Server.Core.Language.Resources.ResourceManager.GetString(key) ?? key;

    /// <summary>
    /// Deep-link into a specific settings tab, e.g. <c>/settings?tab=logging</c>.
    /// Used by the global search so a settings result opens straight on its tab.
    /// Ignored when the tab is missing/unknown or the user lacks permission for it.
    /// </summary>
    [Parameter]
    [SupplyParameterFromQuery(Name = "tab")]
    public string? Tab { get; set; }

    [Inject] private NavigationManager Nav { get; set; } = default!;

    private SettingsTab _activeTab = SettingsTab.Language;
    private bool _initialLoadComplete;

    // The active tab's save banner registers here; unsaved changes are asked about before leaving.
    private readonly UnsavedChangesGuard _guard = new();

    // Where the user wanted to go while the tab had unsaved changes.
    private bool _leavePending;
    private SettingsTab? _pendingTab;
    private string? _pendingUrl;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
            return;

        await VM.LoadAsync();

        if (!VM.CanManageSettings)
        {
            // First permitted tab in the visual (grouped) order of Settings.razor.
            if (VM.CanManageMailServer)
                _activeTab = SettingsTab.MailServer;
            else if (VM.CanManageCertificates)
                _activeTab = SettingsTab.Certificate;
            else if (VM.CanManageDataServices)
                _activeTab = SettingsTab.DataServices;
            else if (VM.CanManageClientDevices)
                _activeTab = SettingsTab.ClientDevices;
            else if (VM.CanManageBackups)
                _activeTab = SettingsTab.Backup;
            else if (VM.CanViewLogs)
                _activeTab = SettingsTab.Logging;
        }

        _initialLoadComplete = true;

        // Honor a ?tab= deep-link once permissions are known; SwitchTab also runs
        // any per-tab data load (e.g. search state) the target tab needs.
        if (TryParseTab(Tab, out var requested) && IsTabPermitted(requested))
            await SwitchTab(requested);

        StateHasChanged();
    }

    protected override async Task OnParametersSetAsync()
    {
        // Query change while already on the page (permissions already resolved).
        if (_initialLoadComplete
            && TryParseTab(Tab, out var requested)
            && IsTabPermitted(requested)
            && requested != _activeTab)
            await SwitchTab(requested);
    }

    internal static bool TryParseTab(string? value, out SettingsTab tab)
    {
        tab = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        // The former "network" and "memory" tabs were merged into "systemstatus"; keep old links working.
        if (value.Equals("network", StringComparison.OrdinalIgnoreCase)
            || value.Equals("memory", StringComparison.OrdinalIgnoreCase))
        {
            tab = SettingsTab.SystemStatus;
            return true;
        }

        return Enum.TryParse(value, ignoreCase: true, out tab)
               && Enum.IsDefined(tab);
    }

    /// <summary>Mirrors the per-tab permission gates in Settings.razor.</summary>
    private bool IsTabPermitted(SettingsTab tab) => tab switch
    {
        SettingsTab.Logging => VM.CanManageSettings || VM.CanViewLogs,
        SettingsTab.AuditLog => VM.CanViewAuditLog,
        SettingsTab.DataServices or SettingsTab.ServiceAccess => VM.CanManageDataServices,
        SettingsTab.Certificate => VM.CanManageCertificates,
        SettingsTab.Backup => VM.CanManageBackups,
        SettingsTab.ClientDevices => VM.CanManageClientDevices,
        SettingsTab.MailServer => VM.CanManageMailServer,
        _ => VM.CanManageSettings,
    };

    private bool HasUnsavedChanges => _initialLoadComplete && _guard.IsDirty;

    private async Task SwitchTab(SettingsTab tab)
    {
        if (tab != _activeTab && HasUnsavedChanges)
        {
            (_leavePending, _pendingTab, _pendingUrl) = (true, tab, null);
            return;
        }
        await ActivateTabAsync(tab);
    }

    private void OnBeforeInternalNavigation(LocationChangingContext context)
    {
        if (!HasUnsavedChanges) return;
        context.PreventNavigation();
        (_leavePending, _pendingTab, _pendingUrl) = (true, null, context.TargetLocation);
        StateHasChanged();
    }

    private void StayOnTab() => (_leavePending, _pendingTab, _pendingUrl) = (false, null, null);

    private async Task DiscardAndLeave()
    {
        await _guard.DiscardAsync();
        await ContinueLeavingAsync();
    }

    // A failed save keeps the user here with the error toast and the changes intact.
    private async Task SaveAndLeave()
    {
        await _guard.SaveAsync();
        if (_guard.IsDirty)
            StayOnTab();
        else
            await ContinueLeavingAsync();
    }

    private async Task ContinueLeavingAsync()
    {
        var (tab, url) = (_pendingTab, _pendingUrl);
        StayOnTab();
        if (tab is { } target) await ActivateTabAsync(target);
        else if (url is not null) Nav.NavigateTo(url);
    }

    private async Task ActivateTabAsync(SettingsTab tab)
    {
        _activeTab = tab;
        VM.ClearMessages();

        // The system status tab resolves the public IP only on demand, once the user reveals it
        // (see NetworkSettings), so it never lands in the page before that.
        if (tab == SettingsTab.Search)
        {
            var loadTask = VM.LoadSearchStateAsync();
            StateHasChanged();
            await loadTask;
        }
        else if (tab == SettingsTab.Certificate)
            await VM.LoadCertificateStateAsync();

        StateHasChanged();
    }
}

internal enum SettingsTab
{
    Language,
    ContextMenu,
    PasswordPolicy,
    SystemStatus,
    Storage,
    DataServices,
    Search,
    CloudAccess,
    ShareLinks,
    Logging,
    Certificate,
    Backup,
    ClientDevices,
    MailServer,
    Domains,
    AccessRestrictions,
    HomeFolders,
    Versioning,
    LoginProtection,
    SecondFactor,
    ServiceAccess,
    AuditLog
}
