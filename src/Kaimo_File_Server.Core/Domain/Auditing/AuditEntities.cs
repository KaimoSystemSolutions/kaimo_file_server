using System.Text;
using Kaimo_File_Server.Core.Security;

namespace Kaimo_File_Server.Core.Domain.Auditing;

/// <summary>
/// What was done. Stored as its number: values are only ever appended, never renumbered or
/// reused. Every value needs a <c>Web_Audit_Action_*</c> text in both language files.
/// </summary>
public enum AuditAction
{
    AuditRetentionChanged = 1,

    Created = 2,
    Changed = 3,
    Deleted = 4,

    PermissionGranted = 5,
    PermissionChanged = 6,
    PermissionRevoked = 7,
    RoleAssigned = 8,
    RoleRemoved = 9,
    MemberAdded = 10,
    MemberRemoved = 11,

    PasswordChanged = 12,
    SecondFactorEnabled = 13,
    SecondFactorRemoved = 14,
    RecoveryCodesRenewed = 15,
    SmbLockLifted = 16,

    // File operations, besides Created, Changed and Deleted. After holds where the object went.
    Renamed = 17,
    Moved = 18,
    Recycled = 19,
    RestoredFromRecycleBin = 20,
    VersionRestored = 21,
    ArchiveExtracted = 22,
    BackupRestored = 23,

    // The same operations when they stopped half way: part of the content is already changed.
    DeletedPartly = 24,
    ArchiveExtractedPartly = 25,
    BackupRestoredPartly = 26,
}

/// <summary>What kind of object it was done to; same rules as <see cref="AuditAction"/> (<c>Web_Audit_Target_*</c>).</summary>
public enum AuditTargetType
{
    Setting = 1,
    User = 2,
    Group = 3,
    Role = 4,
    Department = 5,
    Share = 6,
    VirtualShare = 7,
    FileOrFolder = 8,
    ShareLink = 9,
    Device = 10,
    StorageConnection = 11,
    Sync = 12,
    BackupRepository = 13,
    BackupJob = 14,
    MailRule = 15,
    MailTemplate = 16,
    SearchExclusion = 17,
}

/// <summary>
/// One line of the audit log: who did what to which object, through which channel. The names are
/// snapshots, so an entry stays readable after its user or object is renamed or deleted; there
/// are no foreign keys. Entries are never updated and leave the table only by age.
/// </summary>
/// <remarks>
/// Texts are cut to their column and freed of characters PostgreSQL refuses when they are set,
/// because names and paths come from clients and one bad value would fail its whole batch.
/// </remarks>
public sealed class AuditEntry
{
    public const int MaxActorNameLength = 256;
    public const int MaxTargetIdLength = 200;
    public const int MaxTargetNameLength = 2000;
    public const int MaxValueLength = 4000;

    public long Id { get; set; }
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;

    public Guid? ActorUserId { get; set; }

    /// <summary>
    /// User name at the time of the event, or the link an anonymous visitor came through (then
    /// without <see cref="ActorUserId"/>); null when the server itself acted.
    /// </summary>
    public string? ActorName { get; set => field = Clean(value, MaxActorNameLength); }

    /// <summary>Transport the request came through; null when the server itself acted.</summary>
    public SecurityChannel? Channel { get; set; }

    public AuditAction Action { get; set; }
    public AuditTargetType TargetType { get; set; }

    /// <summary>Stable id of the object: a GUID, or the key of a setting. File operations carry the id of the share.</summary>
    public string? TargetId { get; set => field = Clean(value, MaxTargetIdLength); }

    /// <summary>Name or path of the object at the time of the event; file operations end the path of a folder with "/".</summary>
    public string TargetName { get; set => field = Clean(value, MaxTargetNameLength) ?? ""; } = "";

    public string? Before { get; set => field = Clean(value, MaxValueLength); }
    public string? After { get; set => field = Clean(value, MaxValueLength); }

    /// <summary>Run id of the sync or backup run that caused it (<c>LogCorrelation.Run</c> in the system logs).</summary>
    public Guid? CorrelationId { get; set; }

    private static string? Clean(string? value, int maxLength)
    {
        if (value is null)
            return null;
        if (value.Length > maxLength)
            value = value[..maxLength];
        // The round trip replaces unpaired surrogates, also one the cut above left behind.
        if (value.AsSpan().ContainsAnyInRange('\uD800', '\uDFFF'))
            value = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(value));
        return value.Replace('\0', '\uFFFD');
    }
}
