using Grpc.Core;
using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Core.Security.Authentication;
using Kaimo_File_Server.Core.Services.DataServices;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Infrastructure.Logging;
using Kaimo_File_Server.SmbBridge.Grpc;

namespace Kaimo_File_Server.SmbBridge.Services;

/// <summary>
/// gRPC facade for SMB protocol/security settings (Phase 4). Reads the values
/// maintained via web UI through <see cref="ISmbConfigStore"/> (fresh, no cache)
/// and provides them to the config sync in the Samba container, which mirrors them
/// via <c>net conf setparm global</c> into Samba's registry. That corresponds to
/// what <c>SmbServer.LoadProtocolSettings()</c> fed into the old .NET SMB server
/// on (re)start.
///
/// The dialect enum is mapped to Samba's tokens here so the shell remains
/// Samba-agnostic. WS-Discovery and Audit-Log are transported as booleans and
/// applied by <c>sync-config.sh</c> via their own Samba mechanisms (the <c>wsdd</c>
/// responder daemon and the <c>full_audit</c> VFS module), not via smb.conf globals.
/// The SMB account lockout and the allowed client networks (<c>hosts allow</c>) come from the
/// login-protection and access-restriction settings.
///
/// Each pull also carries runtime information in both directions: the request reports the
/// running Samba version (stored for the file services tab), and the reply hands out the latest
/// "reset client caches" request, which sync-config.sh applies once by disconnecting every session.
/// </summary>
public sealed class ConfigGrpcService : ConfigService.ConfigServiceBase
{
    private readonly ISmbConfigStore _config;
    private readonly IConfigRepository _settings;
    private readonly ILoggingConfigStore _loggingConfig;
    private readonly LoggingLevelConfigurationSource _loggingSource;
    private readonly ILogger<ConfigGrpcService> _logger;
    private readonly ReportedSambaVersionCache _versionCache;

    public ConfigGrpcService(
        ISmbConfigStore config,
        IConfigRepository settings,
        ILoggingConfigStore loggingConfig,
        LoggingLevelConfigurationSource loggingSource,
        ILogger<ConfigGrpcService> logger,
        ReportedSambaVersionCache? versionCache = null)
    {
        _config = config;
        _settings = settings;
        _loggingConfig = loggingConfig;
        _loggingSource = loggingSource;
        _logger = logger;
        _versionCache = versionCache ?? new ReportedSambaVersionCache();
    }

    public override async Task<ProtocolSettingsReply> GetProtocolSettings(
        GetProtocolSettingsRequest request, ServerCallContext context)
    {
        CancellationToken cancellationToken =
            context?.CancellationToken ?? CancellationToken.None;
        var s = await _config.GetProtocolSettingsAsync()
            .WaitAsync(cancellationToken); // already normalized (Min <= Max)
        bool enabled = await _config.IsSmbEnabledAsync()
            .WaitAsync(cancellationToken);
        string databaseLogLevel = await _loggingConfig.GetLevelAsync()
            .WaitAsync(cancellationToken);
        string effectiveLogLevel =
            _loggingSource.ResolveLevel(databaseLogLevel) ?? LoggingConfigKeys.DefaultLevel;
        // Fresh reads: the web UI writes both in another process, and this cache would hold them for minutes.
        var protection = await _settings.LoadLoginProtectionAsync(fresh: true)
            .WaitAsync(cancellationToken);
        // The recovery switch must also lift hosts allow, or a wrong list would lock everyone out of SMB.
        var restrictions = AccessRestrictionSettings.DisabledByEnvironment
            ? AccessRestrictionSettings.Default()
            : await _settings.GetFreshAsync(AccessRestrictionSettings.ConfigKey, AccessRestrictionSettings.Default())
                  .WaitAsync(cancellationToken) ?? AccessRestrictionSettings.Default();

        var reply = new ProtocolSettingsReply
        {
            MinProtocol = ToSambaDialect(s.MinVersion),
            MaxProtocol = ToSambaDialect(s.MaxVersion),
            RequireSigning = s.RequireSigning,
            RequireEncryption = s.RequireEncryption,
            Enabled = enabled,
            EnableWsDiscovery = s.EnableWsDiscovery,
            EnableAuditLog = s.EnableAuditLog,
            LogLevel = effectiveLogLevel,
            LockoutEnabled = protection.SmbLockoutEnabled,
            LockoutAttempts = protection.SmbLockoutAttempts,
            LockoutMinutes = protection.SmbLockoutMinutes,
        };
        reply.HostsAllow.AddRange(restrictions.SmbHostsAllow());
        if (await ReadCacheResetRequestAsync(cancellationToken) is { } cacheResetRequestedAt)
            reply.CacheResetRequestedAt = cacheResetRequestedAt;

        await StoreSambaVersionAsync(request?.SambaVersion, cancellationToken);

        _logger.LogInformation(
            "GetProtocolSettings -> min={Min} max={Max} signing={Sign} encrypt={Enc} enabled={Enabled} wsdd={Wsdd} audit={Audit} log={LogLevel} lockout={Lockout}/{Attempts}/{Minutes} hostsAllow={HostsAllow} cacheReset={CacheReset}",
            reply.MinProtocol, reply.MaxProtocol, reply.RequireSigning, reply.RequireEncryption,
            reply.Enabled, reply.EnableWsDiscovery, reply.EnableAuditLog, reply.LogLevel,
            reply.LockoutEnabled, reply.LockoutAttempts, reply.LockoutMinutes, reply.HostsAllow.Count,
            reply.HasCacheResetRequestedAt ? reply.CacheResetRequestedAt.ToString() : "unknown");
        return reply;
    }

    /// <summary>
    /// Latest "reset client caches" request (unix ms, 0 = none), or <c>null</c> when it cannot be
    /// read. The reply then leaves the field unset ("unknown"), so sync-config.sh keeps its applied
    /// state instead of blocking the protocol settings or mistaking the failure for "no request".
    /// </summary>
    private async Task<long?> ReadCacheResetRequestAsync(CancellationToken cancellationToken)
    {
        try
        {
            long requestedAt = await _settings.GetFreshAsync(SmbConfigKeys.CacheResetRequestedAtKey, 0L)
                .WaitAsync(cancellationToken);
            return Math.Max(0L, requestedAt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Reading the SMB client cache reset request failed; it is sent as unknown.");
            return null;
        }
    }

    /// <summary>Longest Samba version string the bridge stores.</summary>
    internal const int MaxSambaVersionLength = 64;

    /// <summary>
    /// Persists the reported Samba version when it differs from the stored one; once stored, the
    /// singleton <see cref="ReportedSambaVersionCache"/> skips the database on later pulls. Purely
    /// informational: a missing/invalid value is ignored and a failed write is only logged,
    /// so it never withholds the protocol settings from the config sync.
    /// </summary>
    private async Task StoreSambaVersionAsync(string? reported, CancellationToken cancellationToken)
    {
        string? version = NormalizeSambaVersion(reported);
        if (version is null || _versionCache.IsStored(version)) return;
        try
        {
            string stored = await _settings.GetFreshAsync(SmbConfigKeys.SambaVersionKey, string.Empty)
                .WaitAsync(cancellationToken);
            if (!string.Equals(stored, version, StringComparison.Ordinal))
            {
                await _settings.SetAsync(SmbConfigKeys.SambaVersionKey, version).WaitAsync(cancellationToken);
                _logger.LogInformation("Samba reported version {SambaVersion}.", version);
            }
            _versionCache.Remember(version);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Storing the reported Samba version failed.");
        }
    }

    /// <summary>Trimmed version, or <c>null</c> unless it is 1-64 chars of letters, digits and <c>.+-_~</c>.</summary>
    internal static string? NormalizeSambaVersion(string? reported)
    {
        string version = reported?.Trim() ?? string.Empty;
        if (version.Length is 0 or > MaxSambaVersionLength) return null;
        foreach (char c in version)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '+' or '-' or '_' or '~'))
                return null;
        }
        return version;
    }

    /// <summary>Maps the transport-agnostic core dialect enum to Samba's tokens.</summary>
    private static string ToSambaDialect(SmbProtocolVersion v) => v switch
    {
        SmbProtocolVersion.Smb202 => "SMB2_02",
        SmbProtocolVersion.Smb210 => "SMB2_10",
        SmbProtocolVersion.Smb300 => "SMB3_00",
        SmbProtocolVersion.Smb302 => "SMB3_02",
        SmbProtocolVersion.Smb311 => "SMB3_11",
        _ => "SMB2_02",
    };
}
