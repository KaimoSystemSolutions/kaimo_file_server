using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Web.Services.Security;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>
/// User edit → "Services" tab: which file services (client app, web login, SMB, WebDAV) the
/// selected user may use. Needs <c>EnableDisableUsers</c> on the user, also on one's own
/// account. Locked switches follow <see cref="ServiceAccessGate.IsLocked"/> like the settings
/// matrix: only the web login of administrators and of one's own account.
/// </summary>
public partial class UserListViewModel
{
    /// <summary>Working copy of the selected user's <see cref="User.ServiceAccess"/>.</summary>
    public UserServiceAccess EditUserServiceAccess { get; set; } = UserServiceAccess.All;

    private UserServiceAccess _servicesOffGlobally;

    /// <summary>The selected user belongs to the Admins group, so the web login cannot be switched off.</summary>
    public bool SelectedUserKeepsWebLogin => UserGroups.Any(g => g.Id == WellKnownGUIDs.GROUP_ADMINS);

    /// <summary>Whether <paramref name="service"/> cannot be switched for the selected user.</summary>
    public bool IsServiceLockedForSelected(UserServiceAccess service)
        => ServiceAccessGate.IsLocked(service, SelectedUserKeepsWebLogin, IsViewingSelf);

    public bool EditUserHasService(UserServiceAccess service)
        => EditUserServiceAccess.HasFlag(service)
           || (service == UserServiceAccess.Web && SelectedUserKeepsWebLogin);

    public void SetEditUserService(UserServiceAccess service, bool allowed)
        => EditUserServiceAccess = allowed ? EditUserServiceAccess | service : EditUserServiceAccess & ~service;

    /// <summary>The service is switched off for everyone on the settings page.</summary>
    public bool IsServiceOffGlobally(UserServiceAccess service) => _servicesOffGlobally.HasFlag(service);

    private async Task LoadEditServicesAsync(User user)
    {
        EditUserServiceAccess = user.ServiceAccess;
        _servicesOffGlobally = UserServiceAccess.None;
        if (_serviceAccess is null) return;
        foreach (var service in FileServiceAccessViewModel.Services)
            if (!await _serviceAccess.IsGloballyEnabledAsync(service))
                _servicesOffGlobally |= service;
    }

    /// <summary>Saves the services; <paramref name="mayEnableDisable"/> is false on one's own account, so it is re-checked there.</summary>
    private async Task SaveEditServicesAsync(User user, bool mayEnableDisable)
    {
        if (!mayEnableDisable && !(IsViewingSelf && await _mgmtAuth.CanManageUserAsync(
                _actorContext!, user.Id, ManagementPermission.EnableDisableUsers)))
            return;

        // Locked switches keep their stored value; the gate exempts administrators anyway.
        var access = ServiceAccessGate.KeepLocked(EditUserServiceAccess, user.ServiceAccess,
            SelectedUserKeepsWebLogin, IsViewingSelf);
        if (access == user.ServiceAccess) return;
        await _userRepo.UpdateServiceAccessAsync(user.Id, access);
        _logger.LogInformation("File services of user {User} set to {Access}", user.Username, access);
    }
}
