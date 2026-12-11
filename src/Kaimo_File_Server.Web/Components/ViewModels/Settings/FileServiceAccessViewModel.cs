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
/// Backs the per-user file-service matrix on the "Service access" settings tab: which user
/// may use the client app, the web login, SMB and WebDAV, plus the default applied to newly
/// created users. The matrix is a working copy: the tab's save banner writes every change at
/// once and reports the outcome as one toast. The web cell of administrators and of the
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

    /// <summary>One user row; <see cref="Access"/> is the working copy, <see cref="SavedAccess"/> what is stored.</summary>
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
        public UserServiceAccess SavedAccess { get; set; } = user.ServiceAccess;

        /// <summary>The cell differs from the stored state.</summary>
        public bool IsChanged(UserServiceAccess service) => ((Access ^ SavedAccess) & service) != 0;

        /// <summary>Saving would take the service away from this user.</summary>
        public bool IsRevoked(UserServiceAccess service) => SavedAccess.HasFlag(service) && !Access.HasFlag(service);

        /// <summary>Whether the cell is not editable (see <see cref="ServiceAccessGate.IsLocked"/>).</summary>
        public bool IsLocked(UserServiceAccess service) => ServiceAccessGate.IsLocked(service, IsAdmin, IsSelf);

        /// <summary>Resource key explaining why the web cell is locked.</summary>
        public string LockReasonKey => IsAdmin ? "Web_FileServices_AdminLocked" : "Web_FileServices_SelfLocked";

        /// <summary>Effective access in the working copy: administrators always keep the web login.</summary>
        public bool Has(UserServiceAccess service)
            => (IsAdmin && service == UserServiceAccess.Web) || Access.HasFlag(service);

        /// <summary>Effective access in the stored state.</summary>
        public bool HasSaved(UserServiceAccess service)
            => (IsAdmin && service == UserServiceAccess.Web) || SavedAccess.HasFlag(service);
    }

    public bool IsLoading { get; private set; } = true;
    public bool LoadFailed { get; private set; }
    public bool CanManage { get; private set; }
    public string? ErrorMessage { get; private set; }

    public IReadOnlyList<Row> Rows { get; private set; } = [];
    public UserServiceAccess DefaultAccess { get; private set; } = UserServiceAccess.All;
    private UserServiceAccess _savedDefaultAccess = UserServiceAccess.All;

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
            DefaultAccess = _savedDefaultAccess = (UserServiceAccess)await config.GetIntAsync(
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

    /// <summary>Users that may use <paramref name="service"/> in the stored state (admins always count for web).</summary>
    public int CountAllowed(UserServiceAccess service) => Rows.Count(r => r.HasSaved(service));

    /// <summary>Rows whose name or username contains <paramref name="filter"/>.</summary>
    public IEnumerable<Row> Filter(string? filter) => string.IsNullOrWhiteSpace(filter)
        ? Rows
        : Rows.Where(r => r.Name.Contains(filter.Trim(), StringComparison.CurrentCultureIgnoreCase)
                       || r.Username.Contains(filter.Trim(), StringComparison.CurrentCultureIgnoreCase));

    // ── Working copy ──

    /// <summary>Number of cells (user rows and default row) that differ from the stored state.</summary>
    public int ChangeCount
        => Rows.Sum(r => Services.Count(r.IsChanged)) + Services.Count(IsDefaultChanged);

    public bool HasUnsavedChanges => ChangeCount > 0;

    public bool IsDefaultChanged(UserServiceAccess service) => ((DefaultAccess ^ _savedDefaultAccess) & service) != 0;

    public bool IsDefaultRevoked(UserServiceAccess service)
        => _savedDefaultAccess.HasFlag(service) && !DefaultAccess.HasFlag(service);

    /// <summary>Any cell would take a service away when saved (red mark, legend in the banner).</summary>
    public bool HasRevocations
        => Rows.Any(r => Services.Any(r.IsRevoked)) || Services.Any(IsDefaultRevoked);

    /// <summary>Switches one service for one user in the working copy.</summary>
    public void Set(Row row, UserServiceAccess service, bool allowed)
    {
        if (!CanManage || row.IsLocked(service)) return;
        row.Access = allowed ? row.Access | service : row.Access & ~service;
    }

    /// <summary>Changes the default for newly created users in the working copy.</summary>
    public void SetDefault(UserServiceAccess service, bool allowed)
    {
        if (!CanManage) return;
        DefaultAccess = allowed ? DefaultAccess | service : DefaultAccess & ~service;
    }

    /// <summary>Throws the working copy away.</summary>
    public void Discard()
    {
        foreach (var row in Rows) row.Access = row.SavedAccess;
        DefaultAccess = _savedDefaultAccess;
    }

    /// <summary>
    /// For the save confirmation: per service, the users who lose it, e.g. "SMB: Alice, Bob".
    /// The default row only affects users created later and is not listed.
    /// </summary>
    public IReadOnlyList<string> RevocationWarnings()
    {
        var format = Resources.ResourceManager.GetString("Web_ServiceAccess_WarnRevoked") ?? "{0}: {1}";
        return Services
            .Select(service => (service, names: Rows.Where(r => r.IsRevoked(service)).Select(r => r.Name).ToList()))
            .Where(x => x.names.Count > 0)
            .Select(x => string.Format(format, ServiceName(x.service), string.Join(", ", x.names)))
            .ToList();
    }

    /// <summary>
    /// Writes every changed row and the default. Rows that were written count as saved even
    /// if a later one fails; whatever failed stays in the working copy for another try.
    /// </summary>
    /// <returns>True when everything was saved.</returns>
    public async Task<bool> SaveAsync()
    {
        ErrorMessage = null;
        var count = ChangeCount;
        if (!CanManage || count == 0) return false;

        var failed = false;
        foreach (var row in Rows.Where(r => r.Access != r.SavedAccess))
        {
            try
            {
                await users.UpdateServiceAccessAsync(row.Id, row.Access);
                // Cached WebDAV Basic logins would otherwise outlive the change for up to a minute.
                if (cache is not null)
                    WebDavBasicAuthenticationHandler.Invalidate(cache, row.Id);
                logger.LogInformation("File services of user {User} set to {Access}", row.Username, row.Access);
                row.SavedAccess = row.Access;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Saving the file services of user {User} failed", row.Username);
                failed = true;
            }
        }

        if (DefaultAccess != _savedDefaultAccess)
        {
            try
            {
                await config.SetAsync(ServiceAccessGate.DefaultAccessKey, (int)DefaultAccess);
                _savedDefaultAccess = DefaultAccess;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Saving the default file services failed");
                failed = true;
            }
        }

        if (failed)
        {
            ReportFailure();
            return false;
        }
        toasts?.Show(string.Format(Resources.ResourceManager.GetString("Web_ServiceAccess_Saved") ?? "{0}", count), ToastType.Success);
        return true;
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
