using System.Text.Json;
using Kaimo_File_Server.Core.Domain.Notifications;
using Kaimo_File_Server.Core.Security;
using C = Kaimo_File_Server.Core.Services.Notifications.NotificationEventCatalog;
using R = Kaimo_File_Server.Core.Services.Notifications.NotificationContextRoles;

namespace Kaimo_File_Server.Core.Services.Notifications;

/// <summary>
/// Typed builders for the catalog events, so a call site stays one line. Payload values are
/// placeholder values for the templates and must never be secrets.
/// </summary>
public static class NotificationEvents
{
    public static NotificationEvent UserCreated(Guid userId, string displayName, string username, Guid? actorId)
        => Build(C.UserCreated, actorId, Roles((R.Affected, userId), (R.Actor, actorId)),
            [("user.displayName", displayName), ("user.username", username)]);

    public static NotificationEvent PasswordReset(Guid userId, string displayName, string username, Guid? actorId)
        => Build(C.UserPasswordReset, actorId, Roles((R.Affected, userId), (R.Actor, actorId)),
            [("user.displayName", displayName), ("user.username", username)]);

    public static NotificationEvent PasswordChanged(Guid userId, string displayName, string username)
        => Build(C.UserPasswordChanged, userId, Roles((R.Affected, userId)),
            [("user.displayName", displayName), ("user.username", username)]);

    /// <param name="change">
    /// <c>enabled</c>, <c>disabled</c>, <c>reset</c> (by an administrator), <c>recovery_code_used</c>
    /// or <c>recovery_codes_regenerated</c>; the templates word each one.
    /// </param>
    public static NotificationEvent SecondFactorChanged(Guid userId, string displayName, string username, string change, Guid? actorId)
        => Build(C.SecondFactorChanged, actorId, Roles((R.Affected, userId), (R.Actor, actorId)),
            [("user.displayName", displayName), ("user.username", username), ("change", change)]);

    /// <remarks>One dedup key per account, so the throttle turns a guessing run into one mail.</remarks>
    public static NotificationEvent SecondFactorFailed(Guid userId, string username, string? remoteAddress)
        => Build(C.SecondFactorFailed, null, Roles((R.Affected, userId)),
            [("user.username", username), ("remoteAddress", remoteAddress ?? "-")],
            "second-factor:" + userId.ToString("N"));

    /// <remarks>
    /// Locks of unknown user names share one dedup key: otherwise spraying invented names
    /// would send one mail per name to the security administrators despite the throttle.
    /// </remarks>
    public static NotificationEvent AccountLocked(Guid? userId, string username, string? remoteAddress, TimeSpan lockedFor)
        => Build(C.AccountLocked, null, Roles((R.Affected, userId)),
            [("user.username", username), ("remoteAddress", remoteAddress ?? "-"), ("lockedMinutes", Math.Max(1, (int)Math.Ceiling(lockedFor.TotalMinutes)).ToString())],
            userId is null ? "lock:unknown-user" : "lock:" + username.Trim().ToLowerInvariant());

    /// <remarks>
    /// All address locks share one dedup key: a distributed attack locks many addresses, and
    /// the throttle must turn that into one mail per window, not one per address.
    /// </remarks>
    public static NotificationEvent AddressLocked(string remoteAddress, SecurityChannel channel, TimeSpan lockedFor)
        => Build(C.AddressLocked, null, Roles(),
            [("remoteAddress", remoteAddress), ("lockedMinutes", Math.Max(1, (int)Math.Ceiling(lockedFor.TotalMinutes)).ToString()),
             ("channel", channel switch { SecurityChannel.Api => "API", SecurityChannel.WebDav => "WebDAV", _ => "Web" })],
            "lock:address");

    public static NotificationEvent UploadReceived(Guid linkId, string linkName, Guid creatorId, string fileName, long size)
        => Build(C.UploadReceived, null, Roles((R.LinkCreator, creatorId)),
            [("link.name", linkName), ("file.name", fileName), ("file.size", FormatSize(size))],
            "upload:" + linkId.ToString("N") + ":" + fileName);

    public static NotificationEvent LinkAccessed(Guid linkId, string linkName, Guid creatorId, string fileName)
        => Build(C.LinkAccessed, null, Roles((R.LinkCreator, creatorId)),
            [("link.name", linkName), ("file.name", fileName)],
            "access:" + linkId.ToString("N"));

    public static NotificationEvent SyncFailed(Guid definitionId, string syncName, Guid? creatorId, string errorCode)
        => Build(C.SyncFailed, null, Roles((R.SyncCreator, creatorId)),
            [("sync.name", syncName), ("errorCode", errorCode)],
            "sync:" + definitionId.ToString("N"));

    public static NotificationEvent SyncNeedsReauthorization(Guid connectionId, string syncName, Guid? creatorId, string errorCode)
        => Build(C.SyncNeedsReauthorization, null, Roles((R.SyncCreator, creatorId)),
            [("sync.name", syncName), ("errorCode", errorCode)],
            "reauth:" + connectionId.ToString("N"));

    public static NotificationEvent BackupFailed(string trigger, string error)
        => Build(C.BackupFailed, null, Roles(),
            [("backup.trigger", trigger), ("error", Truncate(error, 500))],
            "backup-failed");

    public static NotificationEvent BackupSucceeded(string trigger, string fileName, long size)
        => Build(C.BackupSucceeded, null, Roles(),
            [("backup.trigger", trigger), ("backup.fileName", fileName), ("backup.size", FormatSize(size))]);

    public static NotificationEvent FileBackupFailed(Guid jobId, string jobName, string repositoryName, Guid? creatorId, string errorCode, string failedSources)
        => Build(C.FileBackupFailed, null, Roles((R.JobCreator, creatorId)),
            [("job.name", jobName), ("repository.name", repositoryName), ("errorCode", errorCode), ("failedSources", Truncate(failedSources, 500))],
            "filebackup-failed:" + jobId.ToString("N"));

    /// <remarks>
    /// Keyed per job: the default rule is not throttled, so every run mails, but a throttle an
    /// administrator sets on the rule limits the mails per job.
    /// </remarks>
    public static NotificationEvent FileBackupSucceeded(Guid jobId, string jobName, string repositoryName, Guid? creatorId, string trigger,
        long filesNew, long filesChanged, long bytesAdded, TimeSpan duration)
        => Build(C.FileBackupSucceeded, null, Roles((R.JobCreator, creatorId)),
            [("job.name", jobName), ("repository.name", repositoryName), ("backup.trigger", trigger),
             ("filesNew", filesNew.ToString(System.Globalization.CultureInfo.InvariantCulture)),
             ("filesChanged", filesChanged.ToString(System.Globalization.CultureInfo.InvariantCulture)),
             ("dataAdded", FormatSize(bytesAdded)),
             ("duration", FormatDuration(duration))],
            "filebackup-succeeded:" + jobId.ToString("N"));

    public static NotificationEvent FileBackupWarnings(Guid jobId, string jobName, string repositoryName, Guid? creatorId, int warningCount)
        => Build(C.FileBackupWarnings, null, Roles((R.JobCreator, creatorId)),
            [("job.name", jobName), ("repository.name", repositoryName), ("warningCount", warningCount.ToString(System.Globalization.CultureInfo.InvariantCulture))],
            "filebackup-warnings:" + jobId.ToString("N"));

    public static NotificationEvent FileBackupStale(Guid jobId, string jobName, string repositoryName, Guid? creatorId, string lastSuccess, int days)
        => Build(C.FileBackupStale, null, Roles((R.JobCreator, creatorId)),
            [("job.name", jobName), ("repository.name", repositoryName), ("lastSuccess", lastSuccess), ("days", days.ToString(System.Globalization.CultureInfo.InvariantCulture))],
            "filebackup-stale:" + jobId.ToString("N"));

    public static NotificationEvent FileBackupCheckFailed(Guid repositoryId, string repositoryName, int errorCount)
        => Build(C.FileBackupCheckFailed, null, Roles(),
            [("repository.name", repositoryName), ("errorCount", errorCount.ToString(System.Globalization.CultureInfo.InvariantCulture))],
            "filebackup-check:" + repositoryId.ToString("N"));

    public static NotificationEvent FileBackupTestRestoreMismatch(Guid repositoryId, string repositoryName, IReadOnlyList<string> files)
        => Build(C.FileBackupTestRestoreMismatch, null, Roles(),
            [("repository.name", repositoryName), ("mismatchCount", files.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("files", Truncate(string.Join(", ", files), 1000))],
            "filebackup-testrestore:" + repositoryId.ToString("N"));

    public static NotificationEvent FileBackupRepositoryUnreachable(Guid repositoryId, string repositoryName, string errorCode)
        => Build(C.FileBackupRepositoryUnreachable, null, Roles(),
            [("repository.name", repositoryName), ("errorCode", errorCode)],
            "filebackup-unreachable:" + repositoryId.ToString("N"));

    public static NotificationEvent FileBackupMaintenanceFailed(Guid repositoryId, string repositoryName, string step, string errorCode)
        => Build(C.FileBackupMaintenanceFailed, null, Roles(),
            [("repository.name", repositoryName), ("step", step), ("errorCode", errorCode)],
            "filebackup-maintenance:" + repositoryId.ToString("N"));

    public static NotificationEvent DeviceRegistered(Guid userId, string username, string deviceName, string platform)
        => Build(C.DeviceRegistered, userId, Roles((R.Affected, userId)),
            [("device.name", deviceName), ("device.platform", platform), ("user.username", username)]);

    public static NotificationEvent CertificateRenewed(DateTime expiresAtUtc)
        => Build(C.CertificateRenewed, null, Roles(),
            [("certificate.expiresAt", expiresAtUtc.ToString("yyyy-MM-dd"))]);

    public static NotificationEvent CertificateRenewalFailed(string error)
        => Build(C.CertificateRenewalFailed, null, Roles(),
            [("error", Truncate(error, 500))],
            "cert-renewal");

    /// <remarks>
    /// Keyed per volume and level: a volume that goes from low to critical mails twice, the
    /// rule's throttle stops repeats of the same level (for example after a restart).
    /// </remarks>
    /// <param name="systemData">
    /// The system data rather than a pool: writes are not blocked there, so the mail must not say so.
    /// </param>
    public static NotificationEvent StorageLowSpace(
        string volumeName, string volumePath, bool critical, long freeBytes, long totalBytes, bool systemData = false)
    {
        var level = critical ? "critical" : "low";
        var percent = totalBytes > 0 ? (int)Math.Round(freeBytes * 100.0 / totalBytes) : 0;
        return Build(C.StorageLowSpace, null, Roles(),
            [("volume.name", volumeName), ("volume.path", volumePath), ("volume.system", systemData ? "true" : "false"),
             ("level", level),
             ("free", FormatSize(freeBytes)), ("freePercent", percent.ToString(System.Globalization.CultureInfo.InvariantCulture))],
            "storage:" + volumePath + ":" + level);
    }

    private static NotificationEvent Build(
        string type, Guid? actorId, Dictionary<string, Guid> roles, (string Key, string Value)[] payload,
        string? dedupKey = null)
        => new()
        {
            Type = type,
            ActorUserId = actorId,
            DedupKey = dedupKey,
            SubjectUserIdsJson = JsonSerializer.Serialize(roles),
            PayloadJson = JsonSerializer.Serialize(payload.ToDictionary(p => p.Key, p => p.Value)),
        };

    private static Dictionary<string, Guid> Roles(params (string Role, Guid? UserId)[] roles)
        => roles.Where(r => r.UserId is { } id && id != Guid.Empty).ToDictionary(r => r.Role, r => r.UserId!.Value);

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    /// <summary>
    /// <c>1 h 2 min 5 s</c>, leading zero units left out; runs of a day or longer keep counting
    /// the hours. The unit symbols read the same in every template language.
    /// </summary>
    public static string FormatDuration(TimeSpan duration)
    {
        var seconds = Math.Max(0, (long)duration.TotalSeconds);
        var (h, m, s) = (seconds / 3600, seconds / 60 % 60, seconds % 60);
        return h > 0 ? FormattableString.Invariant($"{h} h {m} min {s} s")
            : m > 0 ? FormattableString.Invariant($"{m} min {s} s")
            : FormattableString.Invariant($"{s} s");
    }

    /// <param name="culture">Number format; mails use the invariant one (default), the web UI its own language.</param>
    public static string FormatSize(long bytes, System.Globalization.CultureInfo? culture = null)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return size.ToString(unit == 0 ? "0" : "0.#", culture ?? System.Globalization.CultureInfo.InvariantCulture) + " " + units[unit];
    }
}
