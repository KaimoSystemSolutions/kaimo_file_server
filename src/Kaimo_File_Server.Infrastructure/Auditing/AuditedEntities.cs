using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Core.Domain.ClientSync;
using Kaimo_File_Server.Core.Domain.Department;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Domain.Notifications;
using Kaimo_File_Server.Core.Security.Acl;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Infrastructure.Configuration;

namespace Kaimo_File_Server.Infrastructure.Auditing;

/// <summary>Reads one column of an entity by its property name.</summary>
internal delegate object? ColumnReader(string property);

/// <summary>
/// An entity whose creation, change and deletion is audited. Every column is in exactly one list:
/// <paramref name="Shown"/> with its value, <paramref name="Masked"/> only as "changed" (secrets,
/// long texts), <paramref name="Ignored"/> not at all (keys, timestamps, runtime state).
/// </summary>
internal sealed record AuditedObject(Type Type, AuditTargetType Target, string[] Shown, string[] Masked, string[] Ignored)
{
    public Func<ColumnReader, string?> Name { get; init; } = column => column("Name") as string;

    /// <summary>Rows that are audited; the others belong to a user's own preferences.</summary>
    public Func<ColumnReader, bool> Applies { get; init; } = _ => true;
}

/// <summary>
/// One row of a link table, seen from the object it belongs to. Ids inside <paramref name="Text"/>
/// are replaced by names later; <paramref name="Subject"/> pairs a removed row with an added one.
/// </summary>
internal sealed record AuditedLink(AuditTargetType Target, Guid TargetId, string Subject, string Text);

/// <summary>A link table: its rows are recorded as an event on the object they belong to.</summary>
internal sealed record AuditedRelation(
    Func<ColumnReader, AuditedLink> Read, AuditAction Added, AuditAction Removed, AuditAction Changed);

/// <summary>Which administrative data is audited, and which of its columns.</summary>
internal static class AuditedEntities
{
    public static readonly IReadOnlyDictionary<Type, AuditedObject> Objects = new AuditedObject[]
    {
        // The password and the SMB unlock request are events of their own, see AdminAuditInterceptor.
        new(typeof(User), AuditTargetType.User,
            ["Username", "Name", "Description", "Email", "FirstName", "LastName", "IsEnabled", "CanChangePassword", "HomeDirectoryEnabled", "ServiceAccess"],
            [],
            ["Id", "PasswordHash", "NtHash", "SecurityStamp", "MustChangePassword", "SmbUnlockRequestedAtUtc", "Photo", "PhotoContentType",
             "PreferredLanguage", "PreferredDateFormat", "PreferredTimeFormat", "PreferredTimeZone", "SearchHidesRecycleBin"])
            { Name = column => column("Username") as string },
        new(typeof(Group), AuditTargetType.Group, ["Name", "DepartmentId"], [], ["Id"]),
        new(typeof(Role), AuditTargetType.Role, ["Name", "ManagementPermissions", "IsSystemRole"], [], ["Id"]),
        new(typeof(Department), AuditTargetType.Department,
            ["Name", "Description", "ParentDepartmentId", "DefaultFilePermission", "Color"], [], ["Id"]),
        // CloudSettings is the legacy sync storage: runtime state and, in old rows, credentials.
        new(typeof(ShareDefinition), AuditTargetType.Share,
            ["Name", "Path", "DepartmentId", "IsEnabled", "IsShareHidden", "IsRecycleEnabled", "IsUserHomes", "RecycleMaxSizeMode", "RecycleMaxSizeBytes", "RecycleRetentionDays"],
            [], ["Id", "CloudSettings"]),
        new(typeof(CloudAccessShare), AuditTargetType.VirtualShare,
            ["Name", "Description", "ConnectionId", "DepartmentId", "RemoteRootPath", "IsEnabled", "Provisioning", "MountShareId", "MountPath"],
            [], ["Id", "RemoteRootItemId", "CreatedAtUtc", "UpdatedAtUtc"]),
        new(typeof(ShareLink), AuditTargetType.ShareLink,
            ["DisplayName", "Kind", "ShareId", "RootRelativePath", "IsDirectory", "CreatedByUserId", "IsEnabled", "BaseAddress", "StartsAtUtc", "ExpiresAtUtc",
             "MaxAccessCount", "MaxBytesPerSecond", "MaxFileSizeBytes", "MaxTotalBytes", "AllowedExtensions",
             "RequireUploaderName", "AllowOverwrite"],
            ["PasswordHash"],
            ["Id", "TokenHash", "ProtectedToken", "LegacyToken", "AccessCount", "UploadedBytes", "CreatedAtUtc", "UpdatedAtUtc"])
            { Name = column => FirstText(column("DisplayName"), column("RootRelativePath")) },
        new(typeof(SyncDevice), AuditTargetType.Device,
            ["UserId", "DisplayName", "Platform", "RevokedAtUtc"], [],
            ["Id", "DisplayNameSetByAdmin", "HardwareIdHash", "PushToken", "CreatedAtUtc", "LastSeenUtc"])
            { Name = column => column("DisplayName") as string },
        new(typeof(StorageConnection), AuditTargetType.StorageConnection,
            ["Name", "ProviderId", "AuthorizationMode", "SettingsJson", "AccountDisplayName", "AccountEmail", "State"],
            ["EncryptedCredentialPayload"],
            ["Id", "CreatedByUserId", "ProviderProfileId", "ProviderAccountId", "ProviderTenantId", "ProviderSubjectId", "EffectiveScopes", "CredentialFormatVersion",
             "ProtectorPurposeVersion", "CredentialUpdatedAtUtc", "LastErrorCode", "CreatedAtUtc", "UpdatedAtUtc", "LastVerifiedAtUtc", "LastSuccessfulUseAtUtc", "ConcurrencyVersion"]),
        new(typeof(SyncDefinition), AuditTargetType.Sync,
            ["DisplayName", "Description", "ConnectionId", "LocalShareId", "LocalPath", "RemotePath", "Mode", "Schedule", "AdvancedSettings", "Enabled", "RunAsUserId"],
            [],
            ["Id", "RemoteProviderItemId", "RequiresRemoteFolderSelection", "CreatedByUserId", "CreatedAtUtc", "UpdatedAtUtc", "MigrationSource", "MigrationSourceChecksum"])
            { Name = column => FirstText(column("DisplayName"), column("LocalPath")) },
        new(typeof(BackupRepository), AuditTargetType.BackupRepository,
            ["Name", "Backend", "SettingsJson", "State", "IsAppendOnly", "MinFreeSpaceGb", "MaintenanceSchedule", "ReadDataMonthly", "TestRestoreSampleSize", "MirrorTargetId",
             "KitDownloadedAtUtc", "KitConfirmedAtUtc"],
            ["EncryptedSecrets", "EncryptedPassword"],
            ["Id", "ResticRepositoryId", "LastMaintenanceSlotUtc", "LastCheckAtUtc", "LastCheckOk", "LastReadDataAtUtc", "KitConfirmedByUserId", "LastReachableAtUtc",
             "LastErrorCode", "CreatedAtUtc", "UpdatedAtUtc"]),
        new(typeof(BackupJob), AuditTargetType.BackupJob,
            ["Name", "RepositoryId", "Enabled", "ContentLevel", "IncludeRecycleBin", "IncludeVersions", "Schedule", "Retention", "AlertAfterDays"],
            [], ["Id", "LastScheduledSlotUtc", "LastRunAtUtc", "LastSuccessAtUtc", "LastStatus", "CreatedByUserId", "CreatedAtUtc", "UpdatedAtUtc"]),
        new(typeof(MailRule), AuditTargetType.MailRule,
            ["Name", "EventType", "Enabled", "RecipientsJson", "ThrottleMinutes"], [], ["Id", "CreatedAtUtc", "UpdatedAtUtc", "UpdatedByUserId"])
            { Name = column => $"{column("EventType")} ({column("Name")})" },
        new(typeof(MailTemplate), AuditTargetType.MailTemplate,
            ["EventType", "Language", "SubjectTemplate"], ["HtmlTemplate", "TextTemplate"], ["Id", "UpdatedAtUtc", "UpdatedByUserId"])
            { Name = column => $"{column("EventType")} ({column("Language")})" },
        new(typeof(SearchExclusion), AuditTargetType.SearchExclusion,
            ["ShareId", "Path", "IsDirectory"], [], ["Id", "UserId", "CreatedAtUtc", "CreatedByUserId"])
            { Name = column => "/" + column("Path"), Applies = column => column("UserId") is null },
    }.ToDictionary(audited => audited.Type);

    public static readonly IReadOnlyDictionary<Type, AuditedRelation> Relations = new Dictionary<Type, AuditedRelation>
    {
        [typeof(AccessEntry)] = new(
            column => new AuditedLink(AuditTargetType.FileOrFolder, (Guid)column("FileMetadataId")!, $"{column("PrincipalId")} {column("EntryType")}",
                $"{column("PrincipalId")}: {column("EntryType")} {column("Permissions")} ({column("Inheritance")})"),
            AuditAction.PermissionGranted, AuditAction.PermissionRevoked, AuditAction.PermissionChanged),
        [typeof(CloudAccessGrant)] = new(
            column => new AuditedLink(AuditTargetType.VirtualShare, (Guid)column("ShareId")!, $"{column("PrincipalId")}",
                $"{column("PrincipalId")}: {column("Permission")}"),
            AuditAction.PermissionGranted, AuditAction.PermissionRevoked, AuditAction.PermissionChanged),
        [typeof(BackupRepositoryDepartment)] = new(
            column => new AuditedLink(AuditTargetType.BackupRepository, (Guid)column("RepositoryId")!, $"{column("DepartmentId")}", $"{column("DepartmentId")}"),
            AuditAction.PermissionGranted, AuditAction.PermissionRevoked, AuditAction.PermissionChanged),
        [typeof(UserGroup)] = new(
            column => new AuditedLink(AuditTargetType.Group, (Guid)column("GroupId")!, $"{column("UserId")}", $"{column("UserId")}"),
            AuditAction.MemberAdded, AuditAction.MemberRemoved, AuditAction.Changed),
        [typeof(DepartmentUser)] = new(
            column => new AuditedLink(AuditTargetType.Department, (Guid)column("DepartmentId")!, $"{column("UserId")}", $"{column("UserId")}"),
            AuditAction.MemberAdded, AuditAction.MemberRemoved, AuditAction.Changed),
        // The principal is a user or a group; the interceptor corrects the type once it knows the name.
        [typeof(ScopedRoleAssignment)] = new(
            column => new AuditedLink(AuditTargetType.User, (Guid)column("PrincipalId")!, $"{column("RoleId")} {column("ScopeType")} {column("ScopeId")}",
                column("ScopeType") is ScopeType.Global ? $"{column("RoleId")} (Global)" : $"{column("RoleId")} ({column("ScopeType")} {column("ScopeId")})"),
            AuditAction.RoleAssigned, AuditAction.RoleRemoved, AuditAction.Changed),
        [typeof(BackupJobSource)] = new(
            column => new AuditedLink(AuditTargetType.BackupJob, (Guid)column("JobId")!, $"{column("Id")}", $"Source: {column("ShareId") ?? column("PoolPath")}"),
            AuditAction.Changed, AuditAction.Changed, AuditAction.Changed),
    };

    public static bool IsAudited(Type type)
        => Objects.ContainsKey(type) || Relations.ContainsKey(type)
           || type == typeof(ConfigSetting) || type == typeof(UserSecondFactor) || type == typeof(UserRecoveryCode);

    // State the server keeps for itself in the settings table. Most of it is written without a user
    // and not recorded for that reason; these can also be written while a user's action runs.
    private static readonly HashSet<string> RuntimeKeys = new(StringComparer.Ordinal)
    {
        AuditRetentionService.ConfigKey, // recorded by the audit log page itself
        DeletedUserRecord.ConfigKey, "system.schema.ready", "services.smb.serverGuid", "services.smb.sambaVersion",
        "notifications.seeded_event_types", SearchConfigKeys.ElasticEnabledKey, // mirrors the search engine
        "search.index.cursor", "search.local.cursor", "search.local.built-version", "search.es.built-index",
    };

    public static bool IsRuntimeState(string key)
        => RuntimeKeys.Contains(key) || key.StartsWith("runtime.", StringComparison.Ordinal) || key.EndsWith(".status", StringComparison.Ordinal);

    private static string? FirstText(params object?[] values)
        => values.OfType<string>().FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
}
