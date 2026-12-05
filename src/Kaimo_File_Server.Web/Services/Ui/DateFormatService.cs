using System.Globalization;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Infrastructure.Time;

namespace Kaimo_File_Server.Web.Services.Ui;

/// <summary>
/// Centralizes how dates/timestamps are rendered across the web UI.
/// The format is a global setting (config key <see cref="ConfigKey"/>) chosen by an
/// administrator; this scoped service loads it once per circuit, mirroring
/// <see cref="ThemeService"/>. Replaces the previously duplicated inline formatting.
/// The date-format setting controls the date part; a separate time-format setting
/// (<see cref="TimeConfigKey"/>) selects 24-hour or 12-hour (AM/PM) time.
/// All stored times are UTC; they are shown in the browser's time zone (sent by
/// <c>themeInit.js</c> as a cookie and handed in through <see cref="UseClientZone"/>),
/// falling back to the server time zone while the browser zone is unknown.
/// </summary>
public class DateFormatService
{
    public const string ConfigKey = "display.dateformat";
    public const string DefaultFormat = "iso";
    public const string TimeConfigKey = "display.timeformat";
    public const string DefaultTimeFormat = "24h";

    private readonly IConfigRepository _config;
    private readonly TimeProvider? _time;
    private TimeZoneInfo? _clientZone;
    private string _format = DefaultFormat;
    private string _timeFormat = DefaultTimeFormat;
    private bool _loaded;

    public DateFormatService(IConfigRepository config, TimeProvider? time = null)
    {
        _config = config;
        _time = time;
    }

    /// <summary>The zone times are shown in: the browser's, else the server time zone.</summary>
    public TimeZoneInfo Zone => _clientZone ?? _time?.LocalTimeZone ?? TimeZoneInfo.Utc;

    /// <summary>Uses the browser's IANA zone for this circuit; unknown ids are ignored.</summary>
    public void UseClientZone(string? zoneId)
    {
        if (!string.IsNullOrWhiteSpace(zoneId) && TimeZoneInfo.TryFindSystemTimeZoneById(zoneId.Trim(), out var zone))
            _clientZone = zone;
    }

    /// <summary>A UTC instant as wall-clock time in <see cref="Zone"/> (Unspecified kind, for inputs).</summary>
    public DateTime ToLocal(DateTime utc)
    {
        var instant = utc.Kind switch
        {
            DateTimeKind.Local => utc.ToUniversalTime(),
            DateTimeKind.Utc => utc,
            _ => DateTime.SpecifyKind(utc, DateTimeKind.Utc),
        };
        return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(instant, Zone), DateTimeKind.Unspecified);
    }

    /// <summary>A wall-clock time entered in the browser's zone as UTC (gap times move past the gap).</summary>
    public DateTime ToUtc(DateTime local) => WallClock.ToUtc(local, Zone);

    public string Current => _format;

    public string CurrentTime => _timeFormat;

    /// <summary>Date-only pattern for the active format (explicit, culture-invariant).</summary>
    public string DatePattern => PatternFor(_format).date;

    /// <summary>Time-only pattern for the active time format (24h or 12h AM/PM).</summary>
    public string TimePattern => TimePatternFor(_timeFormat);

    /// <summary>Date + time pattern combining the active date and time formats.</summary>
    public string DateTimePattern => $"{DatePattern} {TimePattern}";

    /// <summary>Loads the configured formats once. Idempotent; safe to call repeatedly.</summary>
    public async Task InitializeAsync()
    {
        if (_loaded)
            return;
        try
        {
            _format = Normalize(await _config.GetStringAsync(ConfigKey, DefaultFormat));
            _timeFormat = NormalizeTime(await _config.GetStringAsync(TimeConfigKey, DefaultTimeFormat));
        }
        catch
        {
            // Config unavailable → keep the defaults (current behavior).
        }
        _loaded = true;
    }

    /// <summary>
    /// Switches this circuit to newly saved formats, so the change shows without a reload.
    /// Other open sessions pick it up on their next page load.
    /// </summary>
    public void Apply(string format, string timeFormat)
    {
        _format = Normalize(format);
        _timeFormat = NormalizeTime(timeFormat);
        _loaded = true;
    }

    /// <summary>Formats a UTC timestamp as local date + time, or <paramref name="nullText"/> when unknown.</summary>
    public string FormatDateTime(DateTime? utc, string nullText = "–")
        => IsKnown(utc)
            ? ToLocal(utc!.Value).ToString(DateTimePattern, CultureInfo.InvariantCulture)
            : nullText;

    /// <summary>Formats an instant as local date + time, or <paramref name="nullText"/> when unknown.</summary>
    public string FormatDateTime(DateTimeOffset? value, string nullText = "–")
        => FormatDateTime(value?.UtcDateTime, nullText);

    /// <summary>Formats a UTC timestamp as a local date (no time), or <paramref name="nullText"/> when unknown.</summary>
    public string FormatDate(DateTime? utc, string nullText = "–")
        => IsKnown(utc)
            ? ToLocal(utc!.Value).ToString(DatePattern, CultureInfo.InvariantCulture)
            : nullText;

    /// <summary>Remote backends without timestamps report <see cref="DateTime.UnixEpoch"/> as a placeholder.</summary>
    private static bool IsKnown(DateTime? utc) => utc.HasValue && utc != DateTime.UnixEpoch;

    /// <summary>Formats a UTC timestamp as a local time (no date) in the active time format.</summary>
    public string FormatTimeOfDay(DateTime utc)
        => ToLocal(utc).ToString(TimePattern, CultureInfo.InvariantCulture);

    /// <summary>Formats an instant as a local time (no date) in the active time format.</summary>
    public string FormatTimeOfDay(DateTimeOffset value) => FormatTimeOfDay(value.UtcDateTime);

    /// <summary>Formats an already-local value as date + time, without re-converting the time zone.</summary>
    public string FormatDateTimeLocal(DateTime local)
        => local.ToString(DateTimePattern, CultureInfo.InvariantCulture);

    /// <summary>Formats a wall-clock time (e.g. a schedule slot) in the active time format.</summary>
    public string FormatTime(TimeOnly time)
        => time.ToString(TimePattern, CultureInfo.InvariantCulture);

    private static string Normalize(string? value)
    {
        var v = value?.Trim().ToLowerInvariant();
        return v is "iso" or "american" or "european" ? v : DefaultFormat;
    }

    private static string NormalizeTime(string? value)
    {
        var v = value?.Trim().ToLowerInvariant();
        return v is "12h" or "24h" ? v : DefaultTimeFormat;
    }

    /// <summary>Maps a date-format key to its date / (24h) date-time patterns. Public for the settings preview.</summary>
    public static (string date, string dateTime) PatternFor(string format) => Normalize(format) switch
    {
        "european" => ("dd.MM.yyyy", "dd.MM.yyyy HH:mm"),
        "american" => ("MM/dd/yyyy", "MM/dd/yyyy HH:mm"),
        _ => ("yyyy-MM-dd", "yyyy-MM-dd HH:mm"), // iso (default)
    };

    /// <summary>Maps a time-format key to its explicit, culture-invariant pattern. Public for the settings preview.</summary>
    public static string TimePatternFor(string timeFormat)
        => NormalizeTime(timeFormat) == "12h" ? "h:mm tt" : "HH:mm";
}
