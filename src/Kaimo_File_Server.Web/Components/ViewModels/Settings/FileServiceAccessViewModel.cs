using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Controllers.WebDav;
using Kaimo_File_Server.Web.Services.Security;
using Kaimo_File_Server.Web.Services.Ui;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Caching.Memory;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>
/// Backs the per-user file-service matrix on the "File services" settings tab: which user
/// may use the client app, the web login, SMB and WebDAV, plus the default applied to newly
/// created users. Every change is saved at once and reported as a toast. The web cell of administrators and of the
/// actor's own row is not editable (see <see cref="ServiceAccessGate.IsLocked"/>).
/// Requires global <see cref="ManagementPermission.EnableDisableUsers"/>.
/// </summary>
public sealed class FileServiceAccessViewModel(
    AuthenticationStateProvider authState,
    IUserContextFactory userContextFactory,
    IManagementAuthService mgmtAuth,
    IUserRepository users,
    IGroupRepository groups,
    IConfigRepository config,
    ILogger<FileServiceAccessViewModel> logger,
    IMemoryCache? cache = null,
    ToastService? toasts = null)
{
    /// <summary>The switchable services in display order.</summary>
    public static readonly UserServiceAccess[] Services =
        [UserServiceAccess.App, UserServiceAccess.Web, UserServiceAccess.Smb, UserServiceAccess.WebDav];

    /// <summary>One user row; <see cref="Access"/> reflects what is stored.</summary>
    public sealed class Row(User user, bool isAdmin, bool isSelf = false)
    {
        public User User { get; } = user;
        public Guid Id { get; } = user.Id;
        public string Name { get; } = user.Name;
        public string Username { get; } = user.Username;
        public bool IsAdmin { get; } = isAdmin;
        /// <summary>The row is the signed-in actor's own account.</summary>
        public bool IsSelf { get; } = isSelf;
        public UserServiceAccess Access { get; set; } = user.ServiceAccess;

        /// <summary>Whether the cell is not editable (see <see cref="ServiceAccessGate.IsLocked"/>).</summary>
        public bool IsLocked(UserServiceAccess service) => ServiceAccessGate.IsLocked(service, IsAdmin, IsSelf);

        /// <summary>Resource key explaining why the web cell is locked.</summary>
        public string LockReasonKey => IsAdmin ? "Web_FileServices_AdminLocked" : "Web_FileServices_SelfLocked";

        /// <summary>Effective access: administrators always keep the web login.</summary>
        public bool Has(UserServiceAccess service)
            => (IsAdmin && service == UserServiceAccess.Web) || Access.HasFlag(service);
    }

    public bool IsLoading { get; private set; } = true;
    public bool LoadFailed { get; private set; }
    public bool CanManage { get; private set; }
    public string? ErrorMessage { get; private set; }

    public IReadOnlyList<Row> Rows { get; private set; } = [];
    public UserServiceAccess DefaultAccess { get; private set; } = UserServiceAccess.All;

    public async Task LoadAsync()
    {
        IsLoading = true;
        LoadFailed = false;
        ErrorMessage = null;
        try
        {
            var actor = await GetCurrentUserAsync();
            CanManage = actor is not null
                && await mgmtAuth.HasGlobalPermissionAsync(actor, ManagementPermission.EnableDisableUsers);
            if (!CanManage)
            {
                Rows = [];
                return;
            }

            var adminIds = (await groups.GetMembersAsync(WellKnownGUIDs.GROUP_ADMINS)).Select(u => u.Id).ToHashSet();
            Rows = (await users.GetAllAsync())
                .OrderBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(u => new Row(u, adminIds.Contains(u.Id), u.Id == actor!.User.Id))
                .ToList();
            DefaultAccess = (UserServiceAccess)await config.GetIntAsync(
                ServiceAccessGate.DefaultAccessKey, (int)UserServiceAccess.All) & UserServiceAccess.All;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Loading the per-user file services failed");
            LoadFailed = true;
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>Users that may use <paramref name="service"/> by their own switch (admins always count for web).</summary>
    public int CountAllowed(UserServiceAccess service) => Rows.Count(r => r.Has(service));

    /// <summary>Rows whose name or username contains <paramref name="filter"/>.</summary>
    public IEnumerable<Row> Filter(string? filter) => string.IsNullOrWhiteSpace(filter)
        ? Rows
        : Rows.Where(r => r.Name.Contains(filter.Trim(), StringComparison.CurrentCultureIgnoreCase)
                       || r.Username.Contains(filter.Trim(), StringComparison.CurrentCultureIgnoreCase));

    /// <summary>Switches one service for one user and saves it; reverts the row on failure.</summary>
    public async Task SetAsync(Row row, UserServiceAccess service, bool allowed)
    {
        ErrorMessage = null;
        if (!CanManage || row.IsLocked(service)) return;

        var previous = row.Access;
        row.Access = allowed ? previous | service : previous & ~service;
        try
        {
            await users.UpdateServiceAccessAsync(row.Id, row.Access);
            // Cached WebDAV Basic logins would otherwise outlive the change for up to a minute.
            if (cache is not null)
                WebDavBasicAuthenticationHandler.Invalidate(cache, row.Id);
            logger.LogInformation("File service {Service} set to {Allowed} for user {User}", service, allowed, row.Username);
            toasts?.Show(string.Format(allowed ? Resources.Web_FileServices_Saved_Allowed : Resources.Web_FileServices_Saved_Revoked,
                row.Name, ServiceName(service)), ToastType.Success);
        }
        catch (Exception ex)
        {
            row.Access = previous;
            logger.LogError(ex, "Saving file service {Service} for user {User} failed", service, row.Username);
            ReportFailure();
        }
    }

    /// <summary>Changes the default for newly created users; existing users stay as they are.</summary>
    public async Task SetDefaultAsync(UserServiceAccess service, bool allowed)
    {
        ErrorMessage = null;
        if (!CanManage) return;

        var previous = DefaultAccess;
        DefaultAccess = allowed ? previous | service : previous & ~service;
        try
        {
            await config.SetAsync(ServiceAccessGate.DefaultAccessKey, (int)DefaultAccess);
            toasts?.Show(string.Format(Resources.Web_FileServices_DefaultSaved, ServiceName(service)), ToastType.Success);
        }
        catch (Exception ex)
        {
            DefaultAccess = previous;
            logger.LogError(ex, "Saving the default file services failed");
            ReportFailure();
        }
    }

    private void ReportFailure()
    {
        ErrorMessage = Resources.ResourceManager.GetString("Web_FileServices_SaveFailed");
        if (ErrorMessage is not null) toasts?.Show(ErrorMessage, ToastType.Error);
    }

    private static string ServiceName(UserServiceAccess service)
        => Resources.ResourceManager.GetString($"Web_FileServices_Service_{service}") ?? service.ToString();

    private async Task<UserContext?> GetCurrentUserAsync()
    {
        var state = await authState.GetAuthenticationStateAsync();
        var username = state.User.Identity?.Name;
        if (string.IsNullOrEmpty(username)) return null;
        return await userContextFactory.CreateByUsernameAsync(username);
    }
}
