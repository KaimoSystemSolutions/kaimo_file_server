using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;
using Kaimo_File_Server.Core.Security.Credentials;
using Kaimo_File_Server.Core.Services.ExternalStorage;

namespace Kaimo_File_Server.Web.Components.ViewModels;

public partial class CloudAccessViewModel
{
    public async Task<InteractiveAuthorization> CreateOneDriveConnectionAsync(string name)
    {
        await EnsureCanManageConnectionsAsync();
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 200)
            throw new ArgumentException(R("Web_CloudAccess_InvalidConnectionName"));
        await EnsureConnectionNameAvailableAsync(name.Trim());
        var connection = new StorageConnection
        {
            CreatedByUserId = _actor!.User.Id,
            ProviderProfileId = WellKnownProviderProfiles.MicrosoftPublicClient,
            ProviderId = "onedrive",
            Name = name.Trim(),
            AuthorizationMode = StorageAuthorizationMode.DeviceCode,
            State = StorageConnectionState.PendingAuthorization
        };
        await _connections.SaveAsync(connection);
        var ticket = await _tickets.IssueAsync(
            connection.Id, string.Empty, "onedrive-access", _actor.User.Id);
        return new InteractiveAuthorization("onedrive", connection.Id, ticket);
    }

    /// <summary>
    /// Creates a pending Dropbox connection and returns the authorization page URL.
    /// Dropbox uses PKCE with only a public application key; no secret is stored.
    /// </summary>
    public async Task<InteractiveAuthorization> CreateDropboxConnectionAsync(string name)
    {
        await EnsureCanManageConnectionsAsync();
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 200)
            throw new ArgumentException(R("Web_CloudAccess_InvalidConnectionName"));
        await EnsureConnectionNameAvailableAsync(name.Trim());
        var connection = new StorageConnection
        {
            CreatedByUserId = _actor!.User.Id,
            ProviderId = "dropbox",
            Name = name.Trim(),
            AuthorizationMode = StorageAuthorizationMode.DelegatedAuthorizationCode,
            State = StorageConnectionState.PendingAuthorization
        };
        await _connections.SaveAsync(connection);
        var ticket = await _tickets.IssueAsync(
            connection.Id, string.Empty, "dropbox-access", _actor.User.Id);
        return new InteractiveAuthorization("dropbox", connection.Id, ticket);
    }

    /// <summary>
    /// Creates a provider-configured protocol connection. Passwords are stored
    /// only in the context-bound credential vault and never in SettingsJson.
    /// <paramref name="authorizationMode"/> picks the mode of a provider that offers
    /// several (SFTP and rsync: key or password); otherwise the provider's single mode is used.
    /// </summary>
    public async Task CreateConfiguredConnectionAsync(
        string providerId,
        string name,
        string settingsJson,
        string? username = null,
        string? password = null,
        string? domain = null,
        byte[]? sshPrivateKey = null,
        StorageAuthorizationMode? authorizationMode = null)
    {
        await EnsureCanManageConnectionsAsync();
        if (_providerCatalog is null)
            throw new NotSupportedException(R("Web_ExternalStorage_ProviderUnsupported"));
        var provider = _providerCatalog.GetRequired(providerId);
        if (authorizationMode is null
                ? provider.AuthorizationModes.Count != 1
                : !provider.AuthorizationModes.Contains(authorizationMode.Value))
            throw new NotSupportedException(R("Web_ExternalStorage_ProviderUnsupported"));
        var mode = authorizationMode ?? provider.AuthorizationModes.Single();
        if (mode is not (StorageAuthorizationMode.HostMount
            or StorageAuthorizationMode.SshKey
            or StorageAuthorizationMode.UsernamePassword
            or StorageAuthorizationMode.NetworkIdentity))
            throw new NotSupportedException(R("Web_ExternalStorage_ProviderUnsupported"));
        string normalizedName = name.Trim();
        if (string.IsNullOrWhiteSpace(normalizedName) || normalizedName.Length > 200)
            throw new ArgumentException(R("Web_CloudAccess_InvalidConnectionName"));
        await EnsureConnectionNameAvailableAsync(normalizedName);
        if (string.IsNullOrWhiteSpace(settingsJson) || settingsJson.Length > 64 * 1024)
            throw new ArgumentException(R("Web_ExternalStorage_InvalidSettings"));
        bool hasUsername = !string.IsNullOrWhiteSpace(username);
        bool hasPassword = !string.IsNullOrEmpty(password);
        if ((string.Equals(provider.Id, "smb", StringComparison.OrdinalIgnoreCase)
             || mode == StorageAuthorizationMode.UsernamePassword && provider.Id is "sftp" or "rsync-ssh")
            && (!hasUsername || !hasPassword))
            throw new ArgumentException(R("Web_ExternalStorage_InvalidCredentials"));
        if (mode == StorageAuthorizationMode.SshKey
            && sshPrivateKey is { Length: > 1024 * 1024 })
            throw new ArgumentException(R("Web_ExternalStorage_InvalidPrivateKey"));

        var connection = new StorageConnection
        {
            CreatedByUserId = _actor!.User.Id,
            ProviderId = provider.Id,
            Name = normalizedName,
            AuthorizationMode = mode,
            SettingsJson = settingsJson,
            State = StorageConnectionState.PendingConfiguration
        };
        if (hasUsername || hasPassword)
        {
            if (!hasUsername || !hasPassword || _credentialVault is null)
                throw new ArgumentException(R("Web_ExternalStorage_InvalidCredentials"));
            var credentials = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["username"] = username!.Trim(),
                ["password"] = password!
            };
            if (!string.IsNullOrWhiteSpace(domain))
                credentials["domain"] = domain.Trim();
            connection.EncryptedCredentialPayload = _credentialVault.ProtectConnectionCredentials(connection, credentials);
            connection.AccountDisplayName = username.Trim();
            connection.CredentialUpdatedAtUtc = DateTime.UtcNow;
        }
        else if (sshPrivateKey is { Length: > 0 })
        {
            if (_credentialVault is null)
                throw new ArgumentException(R("Web_ExternalStorage_InvalidPrivateKey"));
            var credentials = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["privateKeyBase64"] = Convert.ToBase64String(sshPrivateKey)
            };
            connection.EncryptedCredentialPayload = _credentialVault.ProtectConnectionCredentials(
                connection, credentials);
            connection.CredentialUpdatedAtUtc = DateTime.UtcNow;
        }
        var health = await provider.TestAsync(connection);
        connection.State = MapUnhealthyState(connection, health);
        connection.LastVerifiedAtUtc = health.CheckedAtUtc;
        connection.LastErrorCode = health.IsHealthy ? null : health.Code;
        await _connections.SaveAsync(connection);
        await LoadAsync();
    }

    public async Task<InteractiveAuthorization> AuthorizeConnectionAsync(Guid connectionId)
    {
        var connection = await GetManagedConnectionAsync(connectionId);
        var provider = _providerCatalog?.GetRequired(connection.ProviderId);
        if (provider is not null
            && !provider.Capabilities.HasFlag(StorageProviderCapabilities.DelegatedAuthorization))
            throw new NotSupportedException(R("Web_ExternalStorage_AuthorizeUnsupported"));

        // Each interactive provider owns its own authorization page and ticket
        // purpose. Device code (OneDrive) and PKCE code paste (Dropbox) differ.
        var (endpoint, purpose) = connection.AuthorizationMode switch
        {
            StorageAuthorizationMode.DeviceCode => ("onedrive", "onedrive-access"),
            StorageAuthorizationMode.DelegatedAuthorizationCode when connection.ProviderId == "dropbox"
                => ("dropbox", "dropbox-access"),
            _ => throw new NotSupportedException(R("Web_ExternalStorage_AuthorizeUnsupported"))
        };
        var ticket = await _tickets.IssueAsync(
            connection.Id, string.Empty, purpose, _actor!.User.Id);
        return new InteractiveAuthorization(endpoint, connection.Id, ticket);
    }

    /// <summary>Updates the display name of a managed provider connection.</summary>
    public async Task UpdateConnectionAsync(Guid connectionId, string name)
    {
        var connection = await GetManagedConnectionAsync(connectionId);
        var normalizedName = name.Trim();
        if (string.IsNullOrWhiteSpace(normalizedName) || normalizedName.Length > 200)
            throw new ArgumentException(R("Web_CloudAccess_InvalidConnectionName"));
        await EnsureConnectionNameAvailableAsync(normalizedName, connection);

        connection.Name = normalizedName;
        await _connections.SaveAsync(connection);
        await LoadAsync();
    }

    /// <summary>
    /// Updates a configured protocol connection in place: display name, connection
    /// settings, and — for username/password providers — the stored credentials.
    /// Leaving the password empty preserves the existing one so the operator can
    /// adjust the username or domain without re-entering it — but only while the
    /// connection settings (host, URL, share, …) are unchanged: otherwise the stored
    /// password would be sent to a target it was never meant for. The provider,
    /// department, and any SSH key material stay unchanged.
    /// </summary>
    public async Task UpdateConfiguredConnectionAsync(
        Guid connectionId,
        string name,
        string settingsJson,
        string? username = null,
        string? password = null,
        string? domain = null)
    {
        var connection = await GetManagedConnectionAsync(connectionId);
        if (_providerCatalog is null)
            throw new NotSupportedException(R("Web_ExternalStorage_ProviderUnsupported"));
        var provider = _providerCatalog.GetRequired(connection.ProviderId);
        if (connection.AuthorizationMode is not (StorageAuthorizationMode.HostMount
            or StorageAuthorizationMode.SshKey
            or StorageAuthorizationMode.UsernamePassword
            or StorageAuthorizationMode.NetworkIdentity))
            throw new NotSupportedException(R("Web_ExternalStorage_ProviderUnsupported"));
        var normalizedName = name.Trim();
        if (string.IsNullOrWhiteSpace(normalizedName) || normalizedName.Length > 200)
            throw new ArgumentException(R("Web_CloudAccess_InvalidConnectionName"));
        await EnsureConnectionNameAvailableAsync(normalizedName, connection);
        if (string.IsNullOrWhiteSpace(settingsJson) || settingsJson.Length > 64 * 1024)
            throw new ArgumentException(R("Web_ExternalStorage_InvalidSettings"));

        if (connection.AuthorizationMode == StorageAuthorizationMode.UsernamePassword
            && string.IsNullOrEmpty(password)
            && !SameTarget(connection.SettingsJson, settingsJson))
            throw new ArgumentException(R("Web_ExternalStorage_PasswordRequiredForChangedTarget"));

        connection.Name = normalizedName;
        connection.SettingsJson = settingsJson;

        if (connection.AuthorizationMode == StorageAuthorizationMode.UsernamePassword)
        {
            if (_credentialVault is null)
                throw new ArgumentException(R("Web_ExternalStorage_InvalidCredentials"));
            var existing = string.IsNullOrWhiteSpace(connection.EncryptedCredentialPayload)
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : _credentialVault.UnprotectConnectionCredentials(connection);
            var resolvedUsername = string.IsNullOrWhiteSpace(username)
                ? existing.GetValueOrDefault("username") ?? string.Empty
                : username.Trim();
            var resolvedPassword = string.IsNullOrEmpty(password)
                ? existing.GetValueOrDefault("password") ?? string.Empty
                : password;
            if (string.IsNullOrWhiteSpace(resolvedUsername) || string.IsNullOrEmpty(resolvedPassword))
                throw new ArgumentException(R("Web_ExternalStorage_InvalidCredentials"));
            var credentials = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["username"] = resolvedUsername,
                ["password"] = resolvedPassword
            };
            if (!string.IsNullOrWhiteSpace(domain))
                credentials["domain"] = domain.Trim();
            // Unchanged credentials keep their ciphertext: a new one counts as changed credentials.
            if (credentials.Count != existing.Count || credentials.Except(existing).Any())
            {
                connection.EncryptedCredentialPayload = _credentialVault.ProtectConnectionCredentials(connection, credentials);
                connection.CredentialUpdatedAtUtc = DateTime.UtcNow;
            }
            connection.AccountDisplayName = resolvedUsername;
        }

        var health = await provider.TestAsync(connection);
        connection.State = MapUnhealthyState(connection, health);
        connection.LastVerifiedAtUtc = health.CheckedAtUtc;
        connection.LastErrorCode = health.IsHealthy ? null : health.Code;
        await _connections.SaveAsync(connection);
        await LoadAsync();
    }

    /// <summary>Compares settings semantically, so reformatted but equal JSON is not a change.</summary>
    internal static bool SameSettings(string? stored, string submitted)
    {
        try
        {
            return System.Text.Json.Nodes.JsonNode.DeepEquals(
                System.Text.Json.Nodes.JsonNode.Parse(stored ?? "null"),
                System.Text.Json.Nodes.JsonNode.Parse(submitted));
        }
        catch (System.Text.Json.JsonException)
        {
            return string.Equals(stored, submitted, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Returns the stored username and domain for prefilling the connection edit
    /// form. The password is never returned; leaving it blank on save keeps it.
    /// </summary>
    public async Task<(string? Username, string? Domain)> GetConnectionCredentialFieldsAsync(Guid connectionId)
    {
        var connection = await GetManagedConnectionAsync(connectionId);
        if (_credentialVault is null || string.IsNullOrWhiteSpace(connection.EncryptedCredentialPayload))
            return (connection.AccountDisplayName, null);
        try
        {
            var credentials = _credentialVault.UnprotectConnectionCredentials(connection);
            return (credentials.GetValueOrDefault("username") ?? connection.AccountDisplayName,
                    credentials.GetValueOrDefault("domain"));
        }
        catch
        {
            return (connection.AccountDisplayName, null);
        }
    }

    /// <summary>Disables or re-enables a connection without removing its consumers.</summary>
    public async Task SetConnectionEnabledAsync(Guid connectionId, bool enabled)
    {
        var connection = await GetManagedConnectionAsync(connectionId);
        connection.State = enabled
            ? RequiresProtectedCredential(connection.AuthorizationMode)
              && string.IsNullOrWhiteSpace(connection.EncryptedCredentialPayload)
                ? StorageConnectionState.PendingAuthorization
                : StorageConnectionState.Ready
            : StorageConnectionState.Disabled;
        connection.LastErrorCode = null;
        await _connections.SaveAsync(connection);
        await LoadAsync();
    }

    /// <summary>Upper bound for one manual connection test; the UI shows the remaining time against it.</summary>
    public static readonly TimeSpan DefaultConnectionTestTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Error code recorded when a connection test exceeds <see cref="ConnectionTestTimeout"/>.</summary>
    public const string ConnectionTestTimeoutCode = "connection_test_timeout";

    /// <summary>Time limit of <see cref="TestConnectionAsync"/>; settable so tests can shorten it.</summary>
    public TimeSpan ConnectionTestTimeout { get; set; } = DefaultConnectionTestTimeout;

    /// <summary>
    /// Verifies a connection through its provider-neutral health contract.
    /// Provider response details remain behind the sanitized provider boundary.
    /// The test is bounded by <see cref="ConnectionTestTimeout"/>; exceeding it is
    /// recorded as an unhealthy result with <see cref="ConnectionTestTimeoutCode"/>.
    /// Cancellation by the caller propagates and records nothing.
    /// </summary>
    public async Task TestConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default)
    {
        var connection = await GetManagedConnectionAsync(connectionId);
        // Provider log lines of this test are found under the connection and this test run.
        using var logScope = _logger.BeginScope(
            LogCorrelation.For(LogCorrelation.Connection, connection.Id, connection.Name).WithRun(Guid.NewGuid(), "test"));
        long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ConnectionTestTimeout);
        try
        {
            LogConnectionTestFinished(await RunConnectionTestAsync(connection, limit.Token), startedAt);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested
                                                 && !cancellationToken.IsCancellationRequested)
        {
            // Re-read: a partially completed legacy test may have replaced the tracked entity.
            connection = await GetManagedConnectionAsync(connectionId);
            var timedOut = new StorageConnectionHealthResult(
                StorageConnectionHealthState.Unavailable, ConnectionTestTimeoutCode, DateTime.UtcNow);
            connection.State = MapUnhealthyState(connection, timedOut);
            connection.LastVerifiedAtUtc = timedOut.CheckedAtUtc;
            connection.LastErrorCode = timedOut.Code;
            await _connections.SaveAsync(connection);
            await LoadAsync();
            LogConnectionTestFinished(connection, startedAt);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The page only says "see the server log", so the reason is kept there, under this test.
            _logger.LogWarning(LogEvents.ConnectionTestFailed, exception, LogMessages.ConnectionTestFailed,
                connection.Name, connectionId);
            throw;
        }
    }

    private void LogConnectionTestFinished(StorageConnection connection, long startedAt)
        => _logger.LogInformation(LogEvents.ConnectionTestFinished, LogMessages.ConnectionTestFinished,
            connection.Name, connection.State, connection.LastErrorCode ?? "ok",
            (long)System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);

    // WaitAsync bounds providers that do not observe the token (e.g. a blocking socket connect).
    private async Task<StorageConnection> RunConnectionTestAsync(StorageConnection connection, CancellationToken cancellationToken)
    {
        Guid connectionId = connection.Id;
        if (_providerCatalog is null)
        {
            if (!string.Equals(connection.ProviderId, "onedrive", StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException(R("Web_ExternalStorage_TestUnsupported"));
            await ListRemoteFoldersAsync(connectionId, "/").WaitAsync(cancellationToken);
            connection = await GetManagedConnectionAsync(connectionId);
            connection.State = StorageConnectionState.Ready;
            connection.LastVerifiedAtUtc = DateTime.UtcNow;
            connection.LastErrorCode = null;
        }
        else
        {
            var result = await _providerCatalog.GetRequired(connection.ProviderId)
                .TestAsync(connection, cancellationToken)
                .WaitAsync(cancellationToken);
            connection.State = MapUnhealthyState(connection, result);
            connection.LastVerifiedAtUtc = result.CheckedAtUtc;
            connection.LastErrorCode = result.IsHealthy ? null : result.Code;
        }
        await _connections.SaveAsync(connection);
        await LoadAsync();
        return connection;
    }

    public async Task<List<CloudDirectoryItem>> ListRemoteFoldersAsync(Guid connectionId, string path)
    {
        var connectionRecord = await GetUsableConnectionAsync(connectionId);
        if (connectionRecord.State != StorageConnectionState.Ready)
            throw new InvalidOperationException(R("Web_CloudAccess_ConnectionNotReady"));
        if (_directoryTargets is not null)
            return (await _directoryTargets.ListDirectoriesAsync(connectionRecord, path))
                .Select(item => new CloudDirectoryItem(item.Name, NormalizeRemotePath(item.Path)))
                .ToList();

        // Compatibility path for isolated legacy hosts without the provider catalog.
        if (!ShareRelativePath.TryNormalizeStrict(path.Trim('/'), out var normalized))
            throw new UnauthorizedAccessException(R("Web_CloudAccess_InvalidRemotePath"));
        await using var connection = _oneDriveConnections.Create(connectionRecord);
        var items = await connection.ListDetailedAsync(normalized);
        return items.Where(x => x.IsDirectory)
            .Select(x => new CloudDirectoryItem(x.Name, "/" + x.Path.Trim('/')))
            .OrderBy(x => x.Name).ToList();
    }

    public async Task DeleteConnectionAsync(Guid connectionId)
    {
        var connection = await GetManagedConnectionAsync(connectionId);
        var result = await _connections.DeleteAsync(connection.Id);
        if (result == StorageConnectionDeleteResult.InUse)
            throw new InvalidOperationException(R("Web_StorageConnection_DeleteInUse"));
        if (result == StorageConnectionDeleteResult.Deleted
            && _providerCatalog?.TryGet(connection.ProviderId, out var provider) == true)
        {
            // The record is already gone: provider cleanup (cached clients, managed files) is
            // best-effort and must not turn a successful delete into an error or skip the reload.
            try { await provider.RevokeAsync(connection); }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Cleanup after deleting storage connection {ConnectionId} failed", connection.Id);
            }
        }
        await LoadAsync();
    }
}
