namespace Kaimo_File_Server.Infrastructure.Time;

/// <summary>
/// The system clock with the administrator-selected server time zone as
/// <see cref="TimeProvider.LocalTimeZone"/>. All containers run in UTC; wall-clock
/// schedules (backup jobs, maintenance, the database backup window, cloud sync hours),
/// notification mails and generated names are evaluated in this zone instead.
/// The value is stored under <see cref="ConfigKey"/> and kept current by
/// <see cref="ServerTimeZoneReloader"/>.
/// </summary>
public sealed class ServerTimeProvider : TimeProvider
{
    public const string ConfigKey = "system.timezone";
    public const string DefaultZoneId = "UTC";

    private volatile TimeZoneInfo _zone = TimeZoneInfo.Utc;

    public override TimeZoneInfo LocalTimeZone => _zone;

    /// <summary>Switches to the given IANA/Windows zone id; unknown or empty ids mean UTC.</summary>
    public void Apply(string? zoneId) => _zone = Resolve(zoneId);

    /// <summary>Resolves a zone id, falling back to UTC for empty or unknown ids.</summary>
    public static TimeZoneInfo Resolve(string? zoneId)
    {
        var id = zoneId?.Trim();
        if (string.IsNullOrEmpty(id) || IsUtcAlias(id))
            return TimeZoneInfo.Utc;
        return TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : TimeZoneInfo.Utc;
    }

    /// <summary>Whether a zone id (including the POSIX form <c>UTC0</c>) means UTC.</summary>
    public static bool IsUtcAlias(string id)
        => id.Trim().ToUpperInvariant() is "UTC" or "UTC0" or "ETC/UTC" or "Z" or "GMT" or "ETC/GMT" or "UCT" or "ETC/UCT";
}
