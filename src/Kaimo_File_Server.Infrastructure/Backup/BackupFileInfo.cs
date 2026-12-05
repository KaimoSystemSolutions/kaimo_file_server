using System.Globalization;
using Kaimo_File_Server.Infrastructure.Time;

namespace Kaimo_File_Server.Infrastructure.Backup;

/// <summary>
/// Metadata about a single backup file on disk. The values are derived from the
/// file name (timestamp + trigger) and the file-system entry (size).
/// </summary>
public sealed record BackupFileInfo(
    string FileName,
    long SizeBytes,
    DateTimeOffset CreatedAt,
    BackupTrigger Trigger);

/// <summary>
/// Naming scheme for backup files: <c>kaimo_yyyyMMdd-HHmmssZ_&lt;trigger&gt;.dump</c> (UTC).
/// Names written before the UTC switch carry no <c>Z</c> and the server's former local
/// time; they are read in the server time zone. A single place builds and parses the
/// name so the scheduler, the retention pruner and the UI stay in sync.
/// </summary>
public static class BackupFileNaming
{
    public const string Prefix = "kaimo_";
    public const string Extension = ".dump";
    private const string TimestampFormat = "yyyyMMdd-HHmmss";

    public static string Build(DateTimeOffset createdAt, BackupTrigger trigger)
        => $"{Prefix}{createdAt.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture)}Z_{trigger.ToFileToken()}{Extension}";

    /// <summary>
    /// Parses a backup file name. Returns <c>null</c> for anything that does not
    /// match the scheme (e.g. <c>.done</c> markers or unrelated files).
    /// </summary>
    public static (DateTimeOffset CreatedAt, BackupTrigger Trigger)? TryParse(string fileName, TimeZoneInfo? legacyZone = null)
    {
        if (!fileName.StartsWith(Prefix, StringComparison.Ordinal)
            || !fileName.EndsWith(Extension, StringComparison.Ordinal))
            return null;

        var core = fileName[Prefix.Length..^Extension.Length];
        var separator = core.IndexOf('_');
        if (separator <= 0)
            return null;

        var timestampPart = core[..separator];
        var triggerPart = core[(separator + 1)..];
        var isUtc = timestampPart.EndsWith('Z');
        if (isUtc)
            timestampPart = timestampPart[..^1];

        if (!DateTime.TryParseExact(
                timestampPart, TimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp))
            return null;

        var utc = isUtc ? DateTime.SpecifyKind(stamp, DateTimeKind.Utc) : WallClock.ToUtc(stamp, legacyZone ?? TimeZoneInfo.Utc);
        BackupTriggerExtensions.TryParseFileToken(triggerPart, out var trigger);
        return (new DateTimeOffset(utc), trigger);
    }
}
