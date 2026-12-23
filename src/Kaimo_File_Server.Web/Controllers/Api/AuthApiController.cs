using System.Security.Cryptography;
using System.Text;
using Kaimo_File_Server.Core.Domain.ClientSync;
using Kaimo_File_Server.Core.Repositories.ClientSync;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Authentication;
using Kaimo_File_Server.Core.Services.Auditing;
using Kaimo_File_Server.Web.Services.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;

namespace Kaimo_File_Server.Web.Controllers.Api;

// ─────────────────────────── request/response DTOs ───────────────────────────

/// <summary>Login credentials plus the device this session belongs to.</summary>
/// <param name="Username">Login name.</param>
/// <param name="Password">Password.</param>
/// <param name="DeviceId">
/// The caller's existing device id, if it already registered one; omit or send
/// null on first login to have a new device created.
/// </param>
/// <param name="DeviceName">Display name for a newly created device.</param>
/// <param name="Platform">Advisory platform hint (e.g. "android", "windows").</param>
/// <param name="HardwareId">
/// Optional stable hardware identifier of the client machine. Only its hash is
/// stored; it lets the server recognize the device again (user + hardware) when
/// the client no longer knows its device id.
/// </param>
public sealed record LoginRequest(
    string Username,
    string Password,
    Guid? DeviceId = null,
    string? DeviceName = null,
    string? Platform = null,
    string? HardwareId = null);

/// <summary>Tokens plus the device id the caller should persist and reuse.</summary>
public sealed record TokenResponse(
    string AccessToken,
    string RefreshToken,
    int ExpiresInSeconds,
    Guid DeviceId);

/// <summary>A presented refresh token.</summary>
public sealed record RefreshRequest(string RefreshToken);

/// <summary>
/// Authentication and device registration for the client API. Login delegates to
/// the shared <see cref="ILoginService"/>, so brute-force lockout and
/// username-enumeration resistance are identical to the web UI. On top of that,
/// every endpoint here shares a fixed request limit per client address
/// (<see cref="RateLimitPolicy"/>), which turns a request flood away before it
/// reaches the login service or the token store.
/// </summary>
[AllowAnonymous]
[Route("api/v1/auth")]
[EnableRateLimiting(RateLimitPolicy)]
public sealed class AuthApiController : ApiControllerBase
{
    public const string RateLimitPolicy = "api-auth";

    /// <summary>Login, refresh and logout requests per client address and minute, together.</summary>
    public const int RequestsPerMinute = 20;

    private readonly ILoginService _loginService;
    private readonly IUserContextFactory _userContextFactory;
    private readonly ISyncDeviceRepository _devices;
    private readonly ApiTokenService _tokens;
    private readonly TimeProvider _clock;
    private readonly ILogger<AuthApiController> _logger;
    private readonly Core.Services.Notifications.INotificationPublisher? _notifications;

    public AuthApiController(
        ILoginService loginService,
        IUserContextFactory userContextFactory,
        ISyncDeviceRepository devices,
        ApiTokenService tokens,
        TimeProvider clock,
        ILogger<AuthApiController> logger,
        Core.Services.Notifications.INotificationPublisher? notifications = null)
    {
        _notifications = notifications;
        _loginService = loginService;
        _userContextFactory = userContextFactory;
        _devices = devices;
        _tokens = tokens;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>Authenticates a user and issues an access + refresh token pair.</summary>
    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        NoStore();

        if (request is null || string.IsNullOrWhiteSpace(request.Username) ||
            string.IsNullOrWhiteSpace(request.Password))
            return ApiBadRequest("credentials_required", "Username and password are required.");

        var result = await _loginService.AuthenticateAsync(
            request.Username, request.Password, HttpContext.Connection.RemoteIpAddress?.ToString(), Request.Host.Host);
        switch (result.Outcome)
        {
            case LoginOutcome.Success:
                var user = result.UserContext!;
                SyncDevice device;
                // This request is anonymous, so the audit log would name nobody for the new device.
                using (AuditActor.Use(new AuditActor(user.User.Id, user.User.Username, SecurityChannel.Api)))
                    device = await ResolveOrCreateDeviceAsync(user.User.Id, request);
                var issued = await _tokens.IssueAsync(user, device.Id);
                return Ok(ToResponse(issued, device.Id));

            case LoginOutcome.LockedOut:
                Response.Headers[HeaderNames.RetryAfter] =
                    ((int)Math.Ceiling(result.RetryAfter.TotalSeconds)).ToString();
                return StatusCode(StatusCodes.Status429TooManyRequests,
                    new ApiError("locked_out", "Too many attempts. Try again later."));

            case LoginOutcome.AccountDisabled:
                // Log the real reason internally, but never disclose it outward:
                // return the same 401 as invalid credentials so a caller cannot tell
                // a disabled (but otherwise valid) account from a wrong password.
                _logger.LogWarning("Login rejected – account disabled: {Username}", request.Username);
                return ApiUnauthorized("Invalid username or password.");

            case LoginOutcome.AddressNotAllowed:
                // Same answer as a wrong password: a distinct one would confirm the credentials.
                _logger.LogWarning("Login rejected – access restriction: {Username}", request.Username);
                return ApiUnauthorized("Invalid username or password.");

            case LoginOutcome.ServiceDisabled:
                // Same answer as a wrong password: a distinct one would confirm the credentials.
                _logger.LogWarning("Login rejected – client app switched off: {Username}", request.Username);
                return ApiUnauthorized("Invalid username or password.");

            default:
                return ApiUnauthorized("Invalid username or password.");
        }
    }

    /// <summary>Rotates a refresh token and returns a new access token.</summary>
    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh([FromBody] RefreshRequest request)
    {
        NoStore();

        var result = await _tokens.RefreshAsync(
            request?.RefreshToken ?? "", HttpContext.Connection.RemoteIpAddress?.ToString(), Request.Host.Host);
        return result.Outcome switch
        {
            RefreshOutcome.Success => Ok(new TokenResponse(
                result.Tokens!.AccessToken,
                result.Tokens.RefreshToken,
                result.Tokens.ExpiresInSeconds,
                DeviceId: Guid.Empty)),
            RefreshOutcome.Reuse => ApiUnauthorized("Refresh token was already used; sign in again."),
            RefreshOutcome.AddressNotAllowed => AddressNotAllowed(),
            RefreshOutcome.ServiceDisabled => StatusCode(StatusCodes.Status403Forbidden,
                new ApiError("service_disabled", "The client app is switched off for this account.")),
            _ => ApiUnauthorized("Refresh token is invalid or expired."),
        };
    }

    /// <summary>Revokes the presented refresh token (sign out on this device).</summary>
    [HttpPost("logout")]
    public async Task<IActionResult> Logout([FromBody] RefreshRequest request)
    {
        NoStore();
        await _tokens.RevokeAsync(request?.RefreshToken ?? "");
        return NoContent();
    }

    // ─────────────────────────── helpers ───────────────────────────

    private async Task<SyncDevice> ResolveOrCreateDeviceAsync(Guid userId, LoginRequest request)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var hardwareIdHash = HashHardwareId(request.HardwareId);

        // Only devices this user owns are candidates (see MatchDevice).
        var existing = MatchDevice(await _devices.GetByUserAsync(userId), request.DeviceId, hardwareIdHash);
        if (existing is not null)
        {
            existing.LastSeenUtc = now;
            // Registrations from before hardware ids adopt the first one reported.
            existing.HardwareIdHash ??= hardwareIdHash;
            // An admin-assigned name wins over the name the client reports.
            if (!existing.DisplayNameSetByAdmin && !string.IsNullOrWhiteSpace(request.DeviceName))
                existing.DisplayName = request.DeviceName!;
            if (!string.IsNullOrWhiteSpace(request.Platform))
                existing.Platform = request.Platform!;
            await _devices.UpdateAsync(existing);
            return existing;
        }

        var created = await _devices.CreateAsync(new SyncDevice
        {
            UserId = userId,
            DisplayName = string.IsNullOrWhiteSpace(request.DeviceName)
                ? "New device"
                : request.DeviceName!,
            Platform = request.Platform ?? string.Empty,
            HardwareIdHash = hardwareIdHash,
            CreatedAtUtc = now,
            LastSeenUtc = now,
        });
        if (_notifications is not null)
            await _notifications.PublishAsync(Core.Services.Notifications.NotificationEvents.DeviceRegistered(
                userId, request.Username, created.DisplayName, created.Platform));
        return created;
    }

    /// <summary>
    /// Picks the registration a sign-in should reuse from the user's own devices:
    /// the presented device id if it is active and its hardware hash does not
    /// contradict the reported one (either side unknown counts as compatible),
    /// otherwise the active device with the same hardware hash. Null means "create
    /// a new device" — so a device id copied to other hardware is never reused, and
    /// different machines of the same user always stay separate devices.
    /// </summary>
    internal static SyncDevice? MatchDevice(
        IEnumerable<SyncDevice> userDevices, Guid? requestedId, string? hardwareIdHash)
    {
        var active = userDevices.Where(d => d.IsActive).ToList();

        if (requestedId is { } id &&
            active.FirstOrDefault(d => d.Id == id) is { } byId &&
            (byId.HardwareIdHash is null || hardwareIdHash is null || byId.HardwareIdHash == hardwareIdHash))
            return byId;

        return hardwareIdHash is null
            ? null
            : active.FirstOrDefault(d => d.HardwareIdHash == hardwareIdHash);
    }

    /// <summary>SHA-256 hex of a reported hardware id; null when absent or implausibly long.</summary>
    internal static string? HashHardwareId(string? hardwareId)
        => string.IsNullOrWhiteSpace(hardwareId) || hardwareId.Length > 256
            ? null
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hardwareId.Trim())));

    private static TokenResponse ToResponse(IssuedTokens issued, Guid deviceId)
        => new(issued.AccessToken, issued.RefreshToken, issued.ExpiresInSeconds, deviceId);

    private void NoStore()
    {
        Response.Headers[HeaderNames.CacheControl] = "no-store";
        Response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
    }
}
