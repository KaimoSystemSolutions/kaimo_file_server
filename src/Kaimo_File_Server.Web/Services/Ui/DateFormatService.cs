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
/// The default for both is <see cref="BrowserFormat"/>: the short date/time patterns of the
/// browser's locale (cookie <c>kaimo_locale</c>, see <see cref="UseClientLocale"/>).
/// All stored times are UTC; they are shown in the browser's time zone (sent by
/// <c>themeInit.js</c> as a cookie and handed in through <see cref="UseClientZone"/>),
/// falling back to the server time zone while the browser zone is unknown.
/// A user's own saved formats and time zone (<see cref="ApplyUserPreferences"/>) win over
/// the global formats and the browser zone.
/// </summary>
public class DateFormatService
{
    public const string ConfigKey = "display.dateformat";
    public const string TimeConfigKey = "display.timeformat";
    /// <summary>Date or time format key: the patterns of the browser's locale.</summary>
    public const string BrowserFormat = "browser";
    public const string DefaultFormat = BrowserFormat;
    public const string DefaultTimeFormat = BrowserFormat;

    private readonly IConfigRepository _config;
    private readonly TimeProvider? _time;
    private TimeZoneInfo? _clientZone;
    private TimeZoneInfo? _userZone;
    private CultureInfo? _clientCulture;
    private string _format = DefaultFormat;
    private string _timeFormat = DefaultTimeFormat;
    private string? _userFormat;
    private string? _userTimeFormat;
    private bool _loaded;

    public DateFormatService(IConfigRepository config, TimeProvider? time = null)
    {
        _config = config;
        _time = time;
    }

    /// <summary>The zone times are shown in: the user's own, else the browser's, else the server time zone.</summary>
    public TimeZoneInfo Zone => _userZone ?? DefaultZone;

    /// <summary>The zone without a user choice: the browser's, else the server time zone.</summary>
    public TimeZoneInfo DefaultZone => _clientZone ?? _time?.LocalTimeZone ?? TimeZoneInfo.Utc;

    /// <summary>The browser's locale (e.g. <c>de-DE</c>) behind <see cref="BrowserFormat"/>, or null while unknown.</summary>
    public string? ClientLocale => _clientCulture?.Name;

    /// <summary>Uses the browser's IANA zone for this circuit; unknown ids are ignored.</summary>
    public void UseClientZone(string? zoneId) => _clientZone = FindZone(zoneId) ?? _clientZone;

    /// <summary>Uses the browser's locale for <see cref="BrowserFormat"/>; unknown names are ignored.</summary>
    public void UseClientLocale(string? locale)
    {
        if (string.IsNullOrWhiteSpace(locale) || locale.Length > 35)
            return;
        try
        {
            var culture = CultureInfo.GetCultureInfo(locale.Trim(), predefinedOnly: true);
            if (!Equals(culture, CultureInfo.InvariantCulture))
                _clientCulture = culture;
        }
        catch (CultureNotFoundException)
        {
            // Unknown locale: browser formats fall back to ISO / 24 h.
        }
    }

    /// <summary>
    /// Applies the signed-in user's own date format, time format and time zone for this circuit;
    /// null, blank or unknown values keep the global formats / the browser zone.
    /// </summary>
    public void ApplyUserPreferences(string? dateFormat, string? timeFormat, string? timeZone)
    {
        _userFormat = IsDateFormat(dateFormat) ? Normalize(dateFormat) : null;
        _userTimeFormat = IsTimeFormat(timeFormat) ? NormalizeTime(timeFormat) : null;
        _userZone = FindZone(timeZone);
    }

    private static TimeZoneInfo? FindZone(string? zoneId)
        => !string.IsNullOrWhiteSpace(zoneId) && TimeZoneInfo.TryFindSystemTimeZoneById(zoneId.Trim(), out var zone)
            ? zone
            : null;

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

    /// <summary>The active date format: the user's own, else the global one.</summary>
    public string Current => _userFormat ?? _format;

    /// <summary>The active time format: the user's own, else the global one.</summary>
    public string CurrentTime => _userTimeFormat ?? _timeFormat;

    /// <summary>The global date format (the default for users without an own choice).</summary>
    public string GlobalFormat => _format;

    /// <summary>The global time format (the default for users without an own choice).</summary>
    public string GlobalTimeFormat => _timeFormat;

    /// <summary>Date-only pattern for the active format (explicit, culture-invariant).</summary>
    public string DatePattern => ResolveDatePattern(Current);

    /// <summary>Time-only pattern for the active time format.</summary>
    public string TimePattern => ResolveTimePattern(CurrentTime);

    /// <summary>
    /// Date pattern of a format key; <see cref="BrowserFormat"/> resolves to the browser locale's
    /// short date pattern (ISO while unknown). Always safe to apply with the invariant culture.
    /// </summary>
    public string ResolveDatePattern(string format)
        => Normalize(format) == BrowserFormat && _clientCulture is { } culture
            ? Literalize(culture.DateTimeFormat.ShortDatePattern, culture.DateTimeFormat)
            : PatternFor(format).date;

    /// <summary>Time pattern of a format key; <see cref="BrowserFormat"/> resolves to the browser locale's short time pattern.</summary>
    public string ResolveTimePattern(string timeFormat)
        => NormalizeTime(timeFormat) == BrowserFormat && _clientCulture is { } culture
            // ICU separates "PM" with a narrow no-break space, which nobody can type into a time field.
            ? Literalize(culture.DateTimeFormat.ShortTimePattern, culture.DateTimeFormat).Replace('\u202F', ' ')
            : TimePatternFor(timeFormat);

    /// <summary>
    /// Quotes the culture's date ('/') and time (':') separators, so the pattern renders the same
    /// with the invariant culture all formatting uses (fixed patterns keep a literal '/').
    /// </summary>
    private static string Literalize(string pattern, DateTimeFormatInfo info)
    {
        var result = new System.Text.StringBuilder(pattern.Length + 8);
        var quote = '\0';
        foreach (var c in pattern)
        {
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                result.Append(c);
            }
            else if (c is '\'' or '"')
            {
                quote = c;
                result.Append(c);
            }
            else if (c == '/') result.Append('\'').Append(info.DateSeparator).Append('\'');
            else if (c == ':') result.Append('\'').Append(info.TimeSeparator).Append('\'');
            else result.Append(c);
        }
        return result.ToString();
    }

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
    /// Switches this circuit to newly saved global formats, so the change shows without a reload
    /// (a user's own formats still win). Other open sessions pick it up on their next page load.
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

    /// <summary>Day and month of a UTC timestamp in the active date format, e.g. for axis labels.</summary>
    public string FormatDayMonth(DateTime utc)
        => ToLocal(utc).ToString(DatePattern.Replace("y", ""), CultureInfo.InvariantCulture)
            .TrimStart(' ', '.', '/', '-', ',').TrimEnd(' ', '/', '-', ',');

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

    /// <summary>Whether <paramref name="value"/> is a known date-format key.</summary>
    public static bool IsDateFormat(string? value)
        => value?.Trim().ToLowerInvariant() is BrowserFormat or "iso" or "american" or "european";

    /// <summary>Whether <paramref name="value"/> is a known time-format key.</summary>
    public static bool IsTimeFormat(string? value)
        => value?.Trim().ToLowerInvariant() is BrowserFormat or "12h" or "24h";

    private static string Normalize(string? value)
        => IsDateFormat(value) ? value!.Trim().ToLowerInvariant() : DefaultFormat;

    private static string NormalizeTime(string? value)
        => IsTimeFormat(value) ? value!.Trim().ToLowerInvariant() : DefaultTimeFormat;

    /// <summary>
    /// Maps a fixed date-format key to its date / (24h) date-time patterns; <see cref="BrowserFormat"/>
    /// and unknown keys give ISO (see <see cref="ResolveDatePattern"/> for the browser's). Public for the settings preview.
    /// </summary>
    public static (string date, string dateTime) PatternFor(string format) => Normalize(format) switch
    {
        "european" => ("dd.MM.yyyy", "dd.MM.yyyy HH:mm"),
        "american" => ("MM/dd/yyyy", "MM/dd/yyyy HH:mm"),
        _ => ("yyyy-MM-dd", "yyyy-MM-dd HH:mm"), // iso (default)
    };

    /// <summary>Maps a fixed time-format key to its explicit, culture-invariant pattern (<see cref="BrowserFormat"/> → 24 h). Public for the settings preview.</summary>
    public static string TimePatternFor(string timeFormat)
        => NormalizeTime(timeFormat) == "12h" ? "h:mm tt" : "HH:mm";
}
