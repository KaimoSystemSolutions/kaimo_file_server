using System.Security.Cryptography;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security.Authentication;
using Kaimo_File_Server.Core.Security.Credentials;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.Configuration;
using Microsoft.AspNetCore.Components.Authorization;
using Kaimo_File_Server.Infrastructure.Services.Identity;
using Kaimo_File_Server.Web.Services.Downloads;

namespace Kaimo_File_Server.Web.Services.ShareLinks;

/// <summary>Fields needed to mint a new public share link (download or upload).</summary>
public sealed record CreateShareLinkRequest(
    Guid ShareId,
    string RootRelativePath,
    bool IsDirectory,
    string DisplayName,
    string? Password,
    DateTime? StartsAtUtc,
    DateTime? ExpiresAtUtc,
    int? MaxAccessCount,
    long? MaxBytesPerSecond,
    // A token reserved up-front so the dialog can show the final URL before the link is
    // persisted. Falls back to a freshly generated one when empty.
    string? Token = null,
    ShareLinkKind Kind = ShareLinkKind.Download,
    // Upload-link policy; ignored for download links.
    long? MaxFileSizeBytes = null,
    long? MaxTotalBytes = null,
    string? AllowedExtensions = null,
    bool RequireUploaderName = false,
    bool AllowOverwrite = false);

/// <summary>
/// Circuit-side coordination for public share links: settings, URL building, creation
/// (with a server-side permission re-check), password verification with brute-force
/// throttling, and issuing the one-time ticket the anonymous download endpoint consumes.
/// </summary>
public sealed class ShareLinkService(
    IShareLinkRepository repository,
    IConfigRepository config,
    IPasswordService passwords,
    ILoginThrottle throttle,
    IManagementAuthService mgmtAuth,
    IUserContextFactory userContexts,
    AuthenticationStateProvider authState,
    PublicDownloadTicketStore tickets,
    ShareLinkTokenProtector? tokenProtector = null,
    IShareRepository? shares = null,
    IFileServiceFactory? fileServices = null)
{
    public async Task<ShareLinkSettings> GetSettingsAsync()
    {
        var settings = await config.GetAsync(ShareLinkSettings.ConfigKey, ShareLinkSettings.Default());
        settings.Normalize();
        return settings;
    }

    /// <summary>
    /// Stores the link settings; requires <see cref="ManagementPermission.ManageSystemSettings"/>
    /// at global scope (same mask as the settings page), otherwise <see cref="UnauthorizedAccessException"/>.
    /// </summary>
    public async Task SaveSettingsAsync(ShareLinkSettings settings)
    {
        var actor = await ResolveActorAsync();
        if (actor is null || !(await mgmtAuth.GetEffectivePermissionsAtAsync(actor, ScopeType.Global, Guid.Empty))
                .HasFlag(ManagementPermission.ManageSystemSettings))
            throw new UnauthorizedAccessException("ManageSystemSettings at global scope is required.");
        settings.Normalize();
        await config.SetAsync(ShareLinkSettings.ConfigKey, settings);
    }

    /// <summary>Generates a fresh, URL-safe token (not persisted).</summary>
    public string GenerateToken()
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>The configured server domains (central setting), normalized.</summary>
    public Task<ServerDomainSettings> GetDomainsAsync() => ServerDomainSettings.LoadAsync(config);

    /// <summary>
    /// Builds the shareable URL for a link from the default server domain, or from
    /// <paramref name="fallbackBase"/> (the address the browser currently uses) when none is set.
    /// </summary>
    public string BuildUrl(ShareLink link, ServerDomainSettings domains, string? fallbackBase)
        => BuildUrl(RevealToken(link) ?? string.Empty, domains, fallbackBase);

    /// <summary>
    /// The plain token of a link (tokens are stored only hashed + encrypted); null when it
    /// cannot be recovered.
    /// </summary>
    public string? RevealToken(ShareLink link)
        => tokenProtector?.Reveal(link) ?? (string.IsNullOrEmpty(link.Token) ? link.LegacyToken : link.Token);

    /// <summary>Builds a shareable URL from a token (also used for the live preview).</summary>
    public static string BuildUrl(string token, ServerDomainSettings domains, string? fallbackBase)
    {
        var baseAddress = domains.DefaultAddress ?? fallbackBase?.Trim().TrimEnd('/');
        return string.IsNullOrEmpty(baseAddress)
            ? $"/shared/{token}"
            : $"{baseAddress}/shared/{token}";
    }

    /// <summary>
    /// Whether a public link may be opened under <paramref name="host"/> (the host the page was
    /// requested under). See <see cref="ShareLinkSettings.RestrictToDefaultDomain"/>.
    /// </summary>
    public Task<bool> IsAllowedHostAsync(string? host) => ShareLinkSettings.AllowsHostAsync(config, host);

    public Task<ShareLink?> GetByTokenAsync(string token) => repository.GetByTokenAsync(token);

    /// <summary>Sets or clears a link's password in place (does not persist). Empty = clear.</summary>
    public void ApplyPassword(ShareLink link, string? newPassword)
        => link.PasswordHash = string.IsNullOrEmpty(newPassword) ? null : passwords.HashPassword(newPassword);

    /// <summary>The management permission that governs links of <paramref name="kind"/>.</summary>
    public static ManagementPermission PermissionFor(ShareLinkKind kind)
        => kind == ShareLinkKind.Upload
            ? ManagementPermission.ManageUploadLinks
            : ManagementPermission.ManageShareLinks;

    /// <summary>
    /// Creates a link after re-checking that the signed-in user may manage links of the requested
    /// kind on the target share and that links of that kind are enabled in the settings. An upload
    /// link additionally requires a folder target and write access of the creator to that folder (the
    /// identity uploads run under). Returns null when any check fails.
    /// </summary>
    public async Task<ShareLink?> CreateAsync(CreateShareLinkRequest request)
    {
        var actor = await ResolveActorAsync();
        if (actor is null) return null;

        var allowed = await mgmtAuth.CanManageShareAsync(
            actor, request.ShareId, PermissionFor(request.Kind));
        if (!allowed) return null;

        if (!(await GetSettingsAsync()).Allows(request.Kind)) return null;

        if (request.Kind == ShareLinkKind.Upload
            && !await CanCreateUploadLinkAsync(actor, request))
            return null;

        var link = new ShareLink
        {
            Token = string.IsNullOrEmpty(request.Token)
                ? await GenerateUniqueTokenAsync()
                : request.Token,
            ShareId = request.ShareId,
            RootRelativePath = request.RootRelativePath,
            IsDirectory = request.IsDirectory,
            DisplayName = request.DisplayName,
            CreatedByUserId = actor.User.Id,
            PasswordHash = string.IsNullOrEmpty(request.Password)
                ? null
                : passwords.HashPassword(request.Password),
            StartsAtUtc = request.StartsAtUtc,
            ExpiresAtUtc = request.ExpiresAtUtc,
            MaxAccessCount = request.MaxAccessCount is > 0 ? request.MaxAccessCount : null,
            MaxBytesPerSecond = request.MaxBytesPerSecond is > 0 ? request.MaxBytesPerSecond : null,
            Kind = request.Kind,
        };
        if (request.Kind == ShareLinkKind.Upload)
        {
            link.MaxFileSizeBytes = request.MaxFileSizeBytes is > 0 ? request.MaxFileSizeBytes : null;
            link.MaxTotalBytes = request.MaxTotalBytes is > 0 ? request.MaxTotalBytes : null;
            link.AllowedExtensions = NormalizeExtensions(request.AllowedExtensions);
            link.RequireUploaderName = request.RequireUploaderName;
            link.AllowOverwrite = request.AllowOverwrite;
        }
        // Stored encrypted so the link can be shown again; the repository adds the lookup hash.
        link.ProtectedToken = tokenProtector?.Protect(link.Token);

        return await repository.CreateAsync(link);
    }

    /// <summary>
    /// Verifies a candidate password against the link, rate-limiting wrong guesses per
    /// (link, client address) and per link with the share-link budgets of
    /// <see cref="LoginProtectionSettings"/>: one address guessing only locks itself out, guessing
    /// spread over many addresses locks the link for everyone. Without a known address only the
    /// link budget applies. Returns whether the guess was correct and, when locked out, how long to wait.
    /// </summary>
    public async Task<(bool Ok, TimeSpan RetryAfter)> VerifyPasswordAsync(
        ShareLink link, string? candidate, string? remoteAddress)
    {
        if (link.PasswordHash is null) return (true, TimeSpan.Zero);

        var settings = await config.LoadLoginProtectionAsync();
        var linkKey = "sharelink:" + link.Id;
        var addressKey = CredentialLoginService.AddressThrottleKey(remoteAddress);
        var budget = new LoginBudget(throttle,
            (addressKey.Length == 0 ? string.Empty : linkKey + addressKey, settings.ShareLinkAddressPolicy, LockoutScope.Address),
            (linkKey, settings.ShareLinkPolicy, LockoutScope.Account));

        // Reserve the attempt before the (slow) BCrypt verify so parallel guesses
        // cannot all slip past the lockout check.
        var (status, _) = budget.Begin();
        if (status.IsLockedOut) return (false, status.RetryAfter);

        bool settled = false;
        try
        {
            var ok = !string.IsNullOrEmpty(candidate) && passwords.VerifyPassword(candidate, link.PasswordHash);
            settled = true;
            if (ok)
            {
                budget.Reset();
                return (true, TimeSpan.Zero);
            }
            var (failure, _) = budget.RegisterFailure();
            return (false, failure.RetryAfter);
        }
        finally
        {
            // A hash error neither counts nor leaks a reservation.
            if (!settled) budget.Release();
        }
    }

    /// <summary>
    /// Issues a one-time public download ticket for the given share-relative paths. The caller
    /// must already have validated the link's window and (if set) password on the circuit.
    /// <paramref name="visitId"/> identifies the visitor (one "link accessed" notification per visit).
    /// </summary>
    public string IssueTicket(ShareLink link, IReadOnlyList<string> relativePaths, bool zip, string downloadName,
        Guid? visitId = null)
        => tickets.Issue(new PublicDownloadTicket(link.Token, relativePaths.ToArray(), downloadName, zip, visitId));

    /// <summary>
    /// The identity anonymous access runs under, or null when the creator no longer
    /// exists or was disabled — a disabled account must not keep serving files.
    /// </summary>
    public async Task<UserContext?> ResolveCreatorAsync(ShareLink link)
    {
        var creator = await userContexts.CreateByUserIdAsync(link.CreatedByUserId);
        return creator is { User.IsEnabled: true } ? creator : null;
    }

    /// <summary>
    /// Normalizes a user-entered extension list for storage (".pdf;.jpg"); null when empty.
    /// </summary>
    public static string? NormalizeExtensions(string? raw)
    {
        var list = ShareLink.ParseExtensions(raw);
        return list.Count == 0 ? null : string.Join(";", list);
    }

    private async Task<bool> CanCreateUploadLinkAsync(UserContext actor, CreateShareLinkRequest request)
    {
        if (!request.IsDirectory) return false;
        if (shares is null || fileServices is null) return false;

        var share = await shares.GetByIdAsync(request.ShareId);
        if (share is null || !share.IsEnabled) return false;

        // Uploads run as the creator, so a link the creator could not write through is useless.
        var fs = fileServices.CreateForShare(share);
        try
        {
            // Probe a child path: checks create rights on the folder and the reserved-path policy
            // (e.g. the recycle bin) exactly like a real upload into it.
            var folder = ShareRelativePath.Normalize(request.RootRelativePath);
            return await fs.CanCreateAsync(folder.Length == 0 ? "upload.probe" : folder + "/upload.probe", actor);
        }
        catch
        {
            return false;
        }
    }

    private async Task<UserContext?> ResolveActorAsync()
    {
        var state = await authState.GetAuthenticationStateAsync();
        var username = state.User.Identity?.Name;
        if (string.IsNullOrEmpty(username)) return null;
        return await userContexts.CreateByUsernameAsync(username);
    }

    private async Task<string> GenerateUniqueTokenAsync()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            if (await repository.GetByTokenAsync(token) is null)
                return token;
        }
        // Astronomically unlikely; widen the token rather than loop forever.
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    }
}
