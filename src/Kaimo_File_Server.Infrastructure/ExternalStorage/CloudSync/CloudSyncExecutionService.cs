using System.Net;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security.Credentials;
using Kaimo_File_Server.Core.Services.Auditing;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Core.Services.ExternalStorage;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Infrastructure.ExternalStorage;
using Microsoft.Extensions.Logging;
using Kaimo_File_Server.Infrastructure.ExternalStorage.Cloud;
using Kaimo_File_Server.Infrastructure.ExternalStorage.Protocols;

namespace Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;

/// <summary>
/// UI-independent entry point shared by manual syncs and future scheduled jobs.
/// It owns operation coordination, fresh configuration loading, provider
/// execution, and narrow runtime-state persistence.
/// </summary>
public interface ICloudSyncExecutionService
{
    Task<CloudSyncExecutionResult> RunAsync(
        Guid shareId,
        string localPath,
        UserContext actor,
        Action<string?, int>? reportProgress = null,
        CancellationToken cancellationToken = default);
}

public enum CloudSyncExecutionResult
{
    Completed,
    CompletedWithErrors,
    Busy,
    Missing,

    /// <summary>
    /// The operation lease ended while transferring (absolute lifetime reached, or taken over
    /// after expiry). Not a failure: the sync stays due and resumes on its next run.
    /// </summary>
    Interrupted
}

public sealed partial class CloudSyncExecutionService(
    IShareRepository shares,
    ISyncDefinitionRepository syncDefinitions,
    IStorageConnectionRepository storageConnections,
    ICredentialVault credentialVault,
    ILegacyCloudSyncMigrationService legacyMigration,
    ICloudProviderFactory providers,
    IFileServiceFactory fileServices,
    ICloudSyncOperationCoordinator operations,
    IStorageConnectionProviderCatalog? storageProviderCatalog = null,
    ISearchService? searchService = null,
    Core.Services.Notifications.INotificationPublisher? notifications = null,
    ILogger<CloudSyncExecutionService>? logger = null,
    ISyncRunRepository? syncRuns = null) : ICloudSyncExecutionService
{
    // A dead target can fail every file of a large tree.
    private const int MaxLoggedFailures = 100;

    public async Task<CloudSyncExecutionResult> RunAsync(
        Guid shareId,
        string localPath,
        UserContext actor,
        Action<string?, int>? reportProgress = null,
        CancellationToken cancellationToken = default)
    {
        string normalizedPath = CloudSyncPaths.Normalize(localPath);
        var operationLease = await operations.TryBeginSyncAsync(
            shareId, normalizedPath, cancellationToken);
        if (operationLease is null)
            return CloudSyncExecutionResult.Busy;

        await using (operationLease)
        {
            // Only the transfer observes the end of the lease (absolute lifetime reached, or lost
            // to another process): it stops instead of overlapping with another owner, and the
            // run ends as Interrupted, neither recorded as failed nor notified. The last
            // successful run stays unchanged, so the scheduler starts it again and it resumes.
            using var transferCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, operationLease.LeaseLost);
            cancellationToken.ThrowIfCancellationRequested();
            await legacyMigration.EnsureMigratedAsync(cancellationToken);
            var share = await shares.GetByIdAsync(shareId);
            var definition = await syncDefinitions.GetBySharePathAsync(
                shareId, normalizedPath, cancellationToken);
            if (share is null || definition is null || !definition.Enabled)
                return CloudSyncExecutionResult.Missing;

            var storageConnection = await storageConnections.GetAsync(
                definition.ConnectionId, cancellationToken);
            if (storageConnection is null || storageConnection.State != StorageConnectionState.Ready)
                return CloudSyncExecutionResult.Missing;

            Dictionary<string, string> credentials = [];
            IStorageSession? providerSession = null;
            // Null for protocol providers until their session opens inside the run below.
            ICloudConnection? connection = null;
            IStorageConnectionProvider? storageProvider = null;
            if (storageProviderCatalog is not null)
            {
                storageProvider = storageProviderCatalog.GetRequired(storageConnection.ProviderId);
                if (!storageProvider.Capabilities.HasFlag(StorageProviderCapabilities.Sync))
                    return CloudSyncExecutionResult.Missing;
            }
            if (storageProvider?.Capabilities.HasFlag(StorageProviderCapabilities.OptimizedSync) == true)
            {
                return await RunOptimizedAsync(
                    storageProvider,
                    storageConnection,
                    share,
                    definition,
                    actor,
                    normalizedPath,
                    reportProgress,
                    cancellationToken,
                    transferCancellation.Token);
            }
            if (storageProvider?.Capabilities.HasFlag(StorageProviderCapabilities.DirectFileAccess) != true
                && storageProvider?.Capabilities.HasFlag(StorageProviderCapabilities.RequiresHostMount) != true)
            {
                credentials = credentialVault.UnprotectConnectionCredentials(storageConnection);
                // The stable ID prevents refresh-token rotation from creating a new
                // live provider cache entry. Providers ignore this neutral key.
                credentials["connectionId"] = storageConnection.Id.ToString("D");
                var legacyFolder = new SyncedFolder(
                    storageConnection.ProviderId, credentials, definition.RemotePath);
                connection = providers.CreateOrLoad(share.Id, legacyFolder);
            }
            var folder = new SyncedFolder(
                storageConnection.ProviderId,
                credentials,
                definition.RemotePath)
            {
                DisplayName = definition.DisplayName,
                Description = definition.Description,
                RequiresRemoteFolderSelection = definition.RequiresRemoteFolderSelection,
                Mode = definition.Mode,
                Schedule = definition.Schedule,
                AdvancedSettings = definition.AdvancedSettings
            };

            // One ACL session per run: share and department default are resolved once.
            var fileService = fileServices.CreateForSyncRun(share);

            // Two-way runs always refresh the converged-state manifest so enabling
            // delete propagation later takes effect on the next run. The previous one is
            // loaded in every mode: it also holds the server times of uploaded files, which a
            // pull needs after a change of the mode. The engine consults it for deletions only
            // when the option is on.
            bool isTwoWay = definition.Mode == SyncMode.TwoWay;
            bool applyDeletions = isTwoWay && definition.AdvancedSettings.SyncDeletions;
            // Push trusts the previous run's index for the same local/remote pair until the
            // configured full-check interval is due (see SyncManifest.UsablePushIndex); with a
            // full comparison it never does, but still records the index so switching back to
            // the index can trust the state the last full run left behind.
            string? pushTarget = definition.Mode == SyncMode.Push
                ? PushTarget(storageConnection.Id, folder.RemotePath, share.Id, normalizedPath)
                : null;
            DateTime runStartedUtc = DateTime.UtcNow;
            string? storedManifest = await syncDefinitions.GetManifestAsync(definition.Id, cancellationToken);
            SyncManifest? previousManifest = SyncManifest.Deserialize(storedManifest);
            // Server times of uploaded files stay valid even when the push index is not trusted.
            SyncManifest? uploadTimes = previousManifest;
            // The mirror's mass-deletion guard measures against everything the last run to this
            // target left on the remote, also when the index is not trusted for this run.
            SyncManifest? lastPush = previousManifest is { Target: { } indexed } && indexed == pushTarget
                ? previousManifest
                : null;
            int pushKnownFiles = lastPush?.Files.Count ?? 0;
            if (pushTarget is not null)
                previousManifest = definition.AdvancedSettings.PushComparison == PushComparisonMode.Full
                    ? null
                    : SyncManifest.UsablePushIndex(previousManifest, pushTarget, runStartedUtc,
                        definition.AdvancedSettings.ResolvePushVerifyInterval());
            SyncManifest? newManifest;
            SyncManifest? interruptedManifest = null;
            var failures = new List<SyncFailure>();
            using var runLog = StartRunLog(definition, share, storageConnection, actor,
                applyDeletions ? previousManifest : lastPush, failures, cancellationToken);
            try
            {
                if (connection is null)
                {
                    // Opened inside the run (SFTP connects here): a refused connection or sign-in
                    // is recorded, notified and logged like any other failed run.
                    providerSession = await storageProvider!.OpenSessionAsync(storageConnection, cancellationToken);
                    var remoteFiles = providerSession.RemoteFiles
                                      ?? throw new NotSupportedException(
                                          "The storage provider does not expose the remote file contract required for synchronization.");
                    connection = new RemoteFileStoreSyncAdapter(storageProvider.DisplayName, remoteFiles);
                }
                // Only the transfer acts for the user in the audit log, not the bookkeeping of the run.
                using var auditActor = AuditActor.Use(
                    new AuditActor(actor.User.Id, actor.User.Username, Channel: null, runLog.RunId));
                newManifest = await connection.SyncAsync(
                    fileService,
                    actor,
                    NormalizeRemotePath(folder.RemotePath),
                    normalizedPath,
                    folder.Mode,
                    // Local deletes route through the share recycle bin when it is
                    // enabled, keeping removed files recoverable.
                    new CloudSyncTransferOptions(folder.AdvancedSettings, share.IsRecycleEnabled)
                    {
                        Recorder = runLog.Recorder,
                        PushMirrorKnownFiles = pushKnownFiles,
                        UploadTimes = uploadTimes,
                        Interrupted = manifest => interruptedManifest = manifest
                    },
                    previousManifest,
                    reportProgress,
                    failures,
                    transferCancellation.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (operationLease.LeaseLost.IsCancellationRequested)
            {
                runLog.Status = SyncRunStatus.Interrupted;
                return CloudSyncExecutionResult.Interrupted;
            }
            catch (Exception exception)
            {
                runLog.ErrorCode = ClassifyError(exception);
                LogRunFailure(definition, exception);
                await syncDefinitions.MarkFailedAsync(
                    definition.Id,
                    DateTime.UtcNow,
                    ClassifyError(exception),
                    cancellationToken);
                if (exception is ProviderRequestException { Category: ProviderErrorCategory.Authentication } authError)
                {
                    await MarkNeedsReauthorizationAsync(storageConnection.Id, authError.ErrorCode, cancellationToken);
                    await PublishAsync(Core.Services.Notifications.NotificationEvents.SyncNeedsReauthorization(
                        storageConnection.Id, SyncName(definition), definition.CreatedByUserId, authError.ErrorCode));
                }
                else
                {
                    await PublishFailedAsync(definition, exception);
                }
                throw;
            }
            finally
            {
                if (interruptedManifest is not null)
                    await KeepUploadTimesAsync(definition, interruptedManifest);
                if (providerSession is not null)
                    await providerSession.DisposeAsync();
            }

            cancellationToken.ThrowIfCancellationRequested();
            var credentialChanges = connection.HasPendingCredentialChanges
                ? connection.GetPendingCredentialChanges()
                : new Dictionary<string, string>();
            DateTime completedAtUtc = DateTime.UtcNow;
            if (credentialChanges.Count > 0)
            {
                foreach (var (key, value) in credentialChanges)
                    credentials[key] = value;
                credentials.Remove("connectionId");
                string protectedCredentials = credentialVault.ProtectConnectionCredentials(
                    storageConnection, credentials);
                // Conditional on the version this run started from: a connection that
                // was disabled or re-authorized meanwhile must keep that newer state and
                // credential, and the connection state itself is never touched here.
                bool persisted = await storageConnections.TryUpdateCredentialAsync(
                    storageConnection.Id,
                    storageConnection.ConcurrencyVersion,
                    protectedCredentials,
                    protectedCredentials.StartsWith("dp:v2:", StringComparison.Ordinal)
                        ? StorageConnection.CurrentProtectorPurposeVersion
                        : 1,
                    cancellationToken);
                if (persisted)
                    connection.AcknowledgeCredentialChanges();
            }

            // A run that copied everything it could but hit individual-item
            // failures is completed (state and manifest are advanced), with the
            // failures recorded so the operator can see exactly what was skipped.
            LogFailures(normalizedPath, failures);
            await syncDefinitions.MarkCompletedAsync(
                definition.Id, completedAtUtc, failures, cancellationToken);

            // Persist the converged tree after every run (two-way, for a ready
            // delete-propagation baseline; every mode, for the browser's local-only
            // detection). A connection that returns none keeps the previous one.
            if (newManifest is not null && pushTarget is not null)
                await SavePushManifestAsync(definition.Id, newManifest, pushTarget,
                    SyncManifest.ReadPushHeader(storedManifest).FullScanRequestedAtUtc, previousManifest, runStartedUtc,
                    cancellationToken);
            else if (newManifest is not null)
                await syncDefinitions.SaveManifestAsync(
                    definition.Id, newManifest.Serialize(), cancellationToken);

            // Compatibility dual-write only. The first-class runtime and protected
            // connection are authoritative; a removed legacy mapping is not an
            // execution failure.
            await shares.UpdateCloudSyncRuntimeStateAsync(
                share.Id,
                normalizedPath,
                completedAtUtc,
                credentialChanges);
            // Only once the run's own state is saved: a failing write must not leave a success in the history.
            runLog.Status = failures.Count > 0 ? SyncRunStatus.PartiallyFailed : SyncRunStatus.Succeeded;
            return failures.Count > 0
                ? CloudSyncExecutionResult.CompletedWithErrors
                : CloudSyncExecutionResult.Completed;
        }
    }

    private void LogFailures(string localPath, IReadOnlyList<SyncFailure> failures)
    {
        foreach (SyncFailure failure in failures.Take(MaxLoggedFailures))
            logger?.LogWarning(
                "Sync of {LocalPath}: {Operation} failed for {Path}: {Reason}",
                localPath, failure.Operation, failure.Path, failure.Reason);
        if (failures.Count > MaxLoggedFailures)
            logger?.LogWarning(
                "Sync of {LocalPath}: {Remaining} more failed items were not logged.",
                localPath, failures.Count - MaxLoggedFailures);
    }

    private Task PublishFailedAsync(SyncDefinition definition, Exception exception)
        => PublishAsync(Core.Services.Notifications.NotificationEvents.SyncFailed(
            definition.Id, SyncName(definition), definition.CreatedByUserId, ClassifyError(exception)));

    // Best-effort and never cancelled: the run already failed, the notice should still go out.
    private Task PublishAsync(Core.Domain.Notifications.NotificationEvent notification)
        => notifications?.PublishAsync(notification, CancellationToken.None) ?? Task.CompletedTask;

    private static string SyncName(SyncDefinition definition)
        => string.IsNullOrWhiteSpace(definition.DisplayName) ? definition.LocalPath : definition.DisplayName;

    /// <summary>
    /// A revoked or expired grant cannot heal by retrying. Parking the connection
    /// in <see cref="StorageConnectionState.NeedsReauthorization"/> stops the
    /// scheduler from hammering the provider (runs require <c>Ready</c>) and tells
    /// the operator what to do.
    /// </summary>
    private async Task MarkNeedsReauthorizationAsync(
        Guid connectionId, string errorCode, CancellationToken cancellationToken)
    {
        try
        {
            var current = await storageConnections.GetAsync(connectionId, cancellationToken);
            if (current is null || current.State != StorageConnectionState.Ready)
                return;
            current.State = StorageConnectionState.NeedsReauthorization;
            current.LastErrorCode = errorCode;
            await storageConnections.SaveAsync(current, cancellationToken);
        }
        catch (StorageConnectionConcurrencyException)
        {
            // Changed concurrently (e.g. just re-authorized); that state wins.
        }
    }

    private async Task<CloudSyncExecutionResult> RunOptimizedAsync(
        IStorageConnectionProvider provider,
        StorageConnection connection,
        ShareDefinition share,
        SyncDefinition definition,
        UserContext actor,
        string normalizedLocalPath,
        Action<string?, int>? reportProgress,
        CancellationToken cancellationToken,
        CancellationToken transferToken)
    {
        if (definition.Mode == SyncMode.TwoWay)
            throw new NotSupportedException(
                "Native rsync transports require an explicit pull or push direction.");

        var direction = definition.Mode == SyncMode.Pull
            ? OptimizedSyncDirection.Pull
            : OptimizedSyncDirection.Push;
        long? transferLimit = direction == OptimizedSyncDirection.Pull
            ? definition.AdvancedSettings.MaxDownloadBytesPerSecond
            : definition.AdvancedSettings.MaxUploadBytesPerSecond;
        var request = new OptimizedSyncRequest(
            share.Path,
            normalizedLocalPath,
            definition.RemotePath,
            direction,
            DeleteExtraneousFiles: false,
            definition.AdvancedSettings.ExcludedExtensions,
            definition.AdvancedSettings.MaxFileSizeBytes,
            transferLimit)
        {
            Progress = reportProgress is null
                ? null
                : progress => reportProgress(RsyncProgressText.Format(progress, direction), progress.Percent)
        };

        IReadOnlyList<string> receivedFiles = [];
        IStorageSession? session = null;
        // rsync reports success or failure as a whole: the run has a status but no change list.
        using var runLog = StartRunLog(definition, share, connection, actor, null, null, cancellationToken,
            hasItemDetails: false);
        try
        {
            session = await provider.OpenSessionAsync(connection, cancellationToken);
            IOptimizedStorageSync optimizedSync = session.OptimizedSync
                ?? throw new NotSupportedException(
                    "The storage provider did not expose its advertised optimized synchronization contract.");
            // Shown until rsync prints its first line (sign-in and the start of the file list).
            reportProgress?.Invoke(
                Resources.ResourceManager.GetString("Web_Jobs_CloudSync_Native")
                ?? "Connecting with rsync…", 0);
            receivedFiles = await optimizedSync.SynchronizeAsync(request, transferToken) ?? [];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (transferToken.IsCancellationRequested)
        {
            // Only the operation lease ended (see RunAsync).
            runLog.Status = SyncRunStatus.Interrupted;
            return CloudSyncExecutionResult.Interrupted;
        }
        catch (Exception exception)
        {
            runLog.ErrorCode = ClassifyError(exception);
            LogRunFailure(definition, exception);
            await syncDefinitions.MarkFailedAsync(
                definition.Id, DateTime.UtcNow, ClassifyError(exception), cancellationToken);
            await PublishFailedAsync(definition, exception);
            throw;
        }
        finally
        {
            if (session is not null)
                await session.DisposeAsync();
        }

        DateTime completedAtUtc = DateTime.UtcNow;
        // The native transport reports success or throws as a whole; it has no
        // per-item failure list to record.
        await syncDefinitions.MarkCompletedAsync(
            definition.Id, completedAtUtc, cancellationToken: cancellationToken);
        await shares.UpdateCloudSyncRuntimeStateAsync(
            share.Id,
            normalizedLocalPath,
            completedAtUtc,
            new Dictionary<string, string>());
        runLog.Status = SyncRunStatus.Succeeded;

        // rsync writes straight to disk, bypassing FileService, so none of the
        // per-file search-index hooks fired. Feed exactly the files rsync reported
        // as received (from --itemize-changes) to the index — no full-share rescan.
        if (searchService is not null && receivedFiles.Count > 0)
            reportProgress?.Invoke(string.Format(
                Resources.ResourceManager.GetString("Web_Jobs_Rsync_Indexing") ?? "Updating search index ({0} files)…",
                receivedFiles.Count.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)), 99);
        await IndexReceivedFilesAsync(receivedFiles, cancellationToken);
        reportProgress?.Invoke(null, 100);
        return CloudSyncExecutionResult.Completed;
    }

    /// <summary>
    /// Indexes the files a pull just wrote to disk. Best-effort per file: the
    /// index is a rebuildable projection, so a disabled search backend or a single
    /// file that vanished between transfer and indexing must never fail a
    /// completed sync.
    /// </summary>
    private async Task IndexReceivedFilesAsync(
        IReadOnlyList<string> absolutePaths, CancellationToken cancellationToken)
    {
        if (searchService is null || absolutePaths.Count == 0)
            return;

        foreach (string absolutePath in absolutePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Stream? content = null;
            try
            {
                content = new FileStream(
                    absolutePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
                // The search service takes ownership of the stream (as WriteFileAsync
                // and reindex do); clear our handle so it is not disposed twice.
                await searchService.onFileCreated(absolutePath, Task.FromResult<Stream>(content), cancellationToken);
                content = null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Skip this file; the manual reindex remains the catch-all repair.
            }
            finally
            {
                if (content is not null)
                    await content.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Maps a sync failure to a stable, explicit error code persisted as
    /// <c>LastErrorCode</c> and rendered as a localized message. It distinguishes
    /// the causes the operator most needs to tell apart — a removed local folder,
    /// a removed remote folder, a broken connection, and denied access — instead
    /// of collapsing everything into a single opaque "sync_failed".
    /// </summary>
    internal static string ClassifyError(Exception exception) => exception switch
    {
        SyncDirectoryMissingException { Endpoint: SyncEndpoint.Local } => "local_path_missing",
        SyncDirectoryMissingException => "remote_path_missing",
        DirectoryNotFoundException => "local_path_missing",
        RemoteStorageAccessDeniedException => "remote_access_denied",
        ProtocolConfigurationException { Code: "rsync_read_denied" } => "rsync_read_denied",
        ProviderRequestException { StatusCode: HttpStatusCode.NotFound } => "remote_path_missing",
        ProviderRequestException providerError => providerError.ErrorCode,
        HttpRequestException => "connection_failed",
        System.Net.Sockets.SocketException => "connection_failed",
        TimeoutException => "connection_failed",
        IOException => "connection_failed",
        _ => "sync_failed"
    };

    private static string NormalizeRemotePath(string? path)
    {
        string normalized = string.IsNullOrWhiteSpace(path)
            ? ""
            : path.Replace('\\', '/').Trim('/');
        return normalized.Length == 0 ? "/" : $"/{normalized}";
    }
}
