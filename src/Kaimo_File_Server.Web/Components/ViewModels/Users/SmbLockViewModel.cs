using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Demo;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Microsoft.AspNetCore.Components.Authorization;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>
/// User details → SMB lockout (AP8e). Samba locks an account itself after too many failed SMB
/// logins; the bridge records that lock in the security overview. This shows the running lock
/// and lets an administrator with <see cref="ManagementPermission.EnableDisableUsers"/> on the
/// user request an unlock, which the Samba user sync applies with its next cycle. Like the other
/// sign-in switches it is not offered for one's own account; the permission is re-checked on
/// the click.
/// </summary>
public sealed class SmbLockViewModel(
    AuthenticationStateProvider authState,
    IUserContextFactory userContextFactory,
    IManagementAuthService mgmtAuth,
    IUserRepository users,
    ISecurityEventRepository securityEvents,
    ILogger<SmbLockViewModel> logger,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    /// <summary>The user shown in the panel. Another one can be selected while an action runs, so an
    /// action keeps its own user and touches the panel only while <see cref="IsShown"/>.</summary>
    private User? _user;

    public bool CanUnlock { get; private set; }

    /// <summary>End of the running SMB lock, when the bridge has recorded one.</summary>
    public DateTime? LockedUntilUtc { get; private set; }

    /// <summary>An unlock was requested in this view; it takes effect with the next Samba user sync.</summary>
    public bool UnlockRequested { get; private set; }

    public bool IsBusy { get; private set; }
    public string? ErrorMessage { get; private set; }

    public async Task LoadAsync(User user)
    {
        _user = user;
        UnlockRequested = false;
        ErrorMessage = null;
        LockedUntilUtc = null;
        try
        {
            var canUnlock = await MayUnlockAsync(user);
            // A lock that began before the last unlock request has been lifted already.
            var lockedUntil = await securityEvents.GetActiveLockUntilAsync(SecurityChannel.Smb, user.Username,
                user.SmbUnlockRequestedAtUtc ?? DateTime.MinValue, _time.GetUtcNow().UtcDateTime);
            if (!IsShown(user)) return;
            CanUnlock = canUnlock;
            LockedUntilUtc = lockedUntil;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load the SMB lockout state of user {UserId}", user.Id);
        }
    }

    public async Task UnlockAsync()
    {
        if (IsBusy) return;
        ErrorMessage = null;
        if (_user is not { } user) return;
        IsBusy = true;
        try
        {
            if (!await MayUnlockAsync(user))
            {
                if (!IsShown(user)) return;
                CanUnlock = false;
                ErrorMessage = R("Web_Settings_NoPermissionChange");
                return;
            }

            var now = _time.GetUtcNow().UtcDateTime;
            await users.RequestSmbUnlockAsync(user.Id, now);
            // The overview stops counting the lock; Samba's next lock is recorded as a new one.
            await securityEvents.EndActiveLocksAsync(SecurityChannel.Smb, user.Username, now);
            user.SmbUnlockRequestedAtUtc = now;
            logger.LogInformation("SMB unlock requested for user {UserId}", user.Id);
            if (!IsShown(user)) return;
            LockedUntilUtc = null;
            UnlockRequested = true;
        }
        catch (ReadOnlyDemoException)
        {
            if (IsShown(user)) ErrorMessage = R("Web_Demo_ReadOnlyNotice");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to request an SMB unlock for user {UserId}", user.Id);
            if (IsShown(user)) ErrorMessage = R("Web_Error_SaveFailed");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool IsShown(User user) => _user?.Id == user.Id;

    private async Task<bool> MayUnlockAsync(User user)
    {
        var state = await authState.GetAuthenticationStateAsync();
        var username = state.User.Identity?.Name;
        var actor = string.IsNullOrEmpty(username) ? null : await userContextFactory.CreateByUsernameAsync(username);
        return actor is not null && actor.User.Id != user.Id
               && await mgmtAuth.CanManageUserAsync(actor, user.Id, ManagementPermission.EnableDisableUsers);
    }

    private static string R(string key) => Resources.ResourceManager.GetString(key) ?? key;
}
