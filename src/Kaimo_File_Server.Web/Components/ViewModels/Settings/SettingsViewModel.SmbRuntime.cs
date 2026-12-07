using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Services.DataServices;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>
/// SMB runtime section of the file services tab: the Samba version the container reported
/// through the bridge, and the "reset client caches" request. Samba's config sync applies a new
/// request within seconds by disconnecting every SMB session once; clients reconnect on their
/// own and re-read directory listings instead of serving them from their local cache.
/// </summary>
public partial class SettingsViewModel
{
    /// <summary>Samba version last reported by the Samba container, or <c>null</c> if none yet.</summary>
    public string? SambaVersion { get; private set; }

    /// <summary>When the last client cache reset was requested (UTC), or <c>null</c> if never.</summary>
    public DateTime? SmbCacheResetRequestedAtUtc { get; private set; }

    /// <summary>Raw stored request value (unix ms), used to keep new requests strictly increasing.</summary>
    private long _smbCacheResetRequestedAt;

    /// <summary>
    /// Re-reads the reported Samba version and the last cache reset request (fresh: written by
    /// other processes). Never throws: both values are informational, so a failed read only logs
    /// and keeps the last known values instead of failing the service status refresh.
    /// </summary>
    private async Task RefreshSmbRuntimeAsync()
    {
        try
        {
            string version = await _config.GetFreshAsync(SmbConfigKeys.SambaVersionKey, string.Empty);
            long requestedAt = await _config.GetFreshAsync(SmbConfigKeys.CacheResetRequestedAtKey, 0L);
            SambaVersion = string.IsNullOrWhiteSpace(version) ? null : version;
            SetCacheResetRequest(requestedAt);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Reading the Samba runtime information failed");
        }
    }

    /// <summary>
    /// Asks Samba to disconnect every SMB session once so clients drop their cached directory
    /// listings. Never throws (runs from a UI event handler); the outcome is a toast.
    /// </summary>
    public async Task<bool> RequestSmbCacheResetAsync()
    {
        ErrorMessage = null;
        SuccessMessage = null;

        if (!CanManageDataServices)
        {
            ErrorMessage = Resources.Web_Settings_NoPermissionDataServices;
            return false;
        }

        // Every new value is applied once; stay above the last one even if the clock stepped back.
        long requestedAt = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _smbCacheResetRequestedAt + 1);
        try
        {
            await _config.SetAsync(SmbConfigKeys.CacheResetRequestedAtKey, requestedAt);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to request an SMB client cache reset");
            ErrorMessage = Resources.Web_FileServices_SmbCacheResetFailed;
            return false;
        }

        SetCacheResetRequest(requestedAt);
        _logger.LogInformation("SMB client cache reset requested; Samba disconnects every session on its next config sync");
        SuccessMessage = Resources.Web_FileServices_SmbCacheResetRequested;
        return true;
    }

    private void SetCacheResetRequest(long unixMs)
    {
        _smbCacheResetRequestedAt = Math.Max(0L, unixMs);
        SmbCacheResetRequestedAtUtc = _smbCacheResetRequestedAt > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(_smbCacheResetRequestedAt).UtcDateTime
            : null;
    }
}
