using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Infrastructure.Time;
using Kaimo_File_Server.Web.Middleware;
using Kaimo_File_Server.Web.Services.Ui;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>Language, date/time display-format and server time zone settings.</summary>
public partial class SettingsViewModel
{
    // ── Language ──

    public string SelectedLanguage { get; set; } = "de";

    public static readonly Dictionary<string, string> AvailableLanguages = new()
    {
        ["de"] = "Deutsch",
        ["en"] = "English",
    };

    // ── Date display format ──

    /// <summary>Selected global date-display format (config key <c>display.dateformat</c>).</summary>
    public string SelectedDateFormat { get; set; } = DateFormatService.DefaultFormat;

    /// <summary>Available date formats: key → resx label key for the option.</summary>
    public static readonly Dictionary<string, string> AvailableDateFormats = new()
    {
        [DateFormatService.BrowserFormat] = "Web_Settings_DateFormat_Browser",
        ["iso"] = "Web_Settings_DateFormat_Iso",
        ["european"] = "Web_Settings_DateFormat_European",
        ["american"] = "Web_Settings_DateFormat_American",
    };

    /// <summary>Selected global time-display format (config key <c>display.timeformat</c>).</summary>
    public string SelectedTimeFormat { get; set; } = DateFormatService.DefaultTimeFormat;

    /// <summary>Available time formats: key → resx label key for the option.</summary>
    public static readonly Dictionary<string, string> AvailableTimeFormats = new()
    {
        [DateFormatService.BrowserFormat] = "Web_Settings_TimeFormat_Browser",
        ["24h"] = "Web_Settings_TimeFormat_24h",
        ["12h"] = "Web_Settings_TimeFormat_12h",
    };

    // ── Server time zone ──

    /// <summary>
    /// Zone of wall-clock schedules and mail times (config key <see cref="ServerTimeProvider.ConfigKey"/>).
    /// The containers run in UTC; the browser shows times in its own zone.
    /// </summary>
    public string SelectedTimeZone { get; set; } = ServerTimeProvider.DefaultZoneId;

    private static readonly Lazy<IReadOnlyList<TimeZoneInfo>> SystemZones = new(() =>
        TimeZoneInfo.GetSystemTimeZones()
            .Where(z => z.Id.Contains('/') && !z.Id.StartsWith("Etc/", StringComparison.Ordinal))
            .OrderBy(z => z.Id, StringComparer.Ordinal)
            .ToList());

    /// <summary>UTC first, then the IANA region zones; <paramref name="selected"/> is always included.</summary>
    public static IReadOnlyList<TimeZoneInfo> TimeZoneOptions(string? selected)
    {
        var zones = new List<TimeZoneInfo> { TimeZoneInfo.Utc };
        zones.AddRange(SystemZones.Value);
        var current = ServerTimeProvider.Resolve(selected);
        if (!zones.Any(z => z.Id == current.Id))
            zones.Insert(1, current);
        return zones;
    }

    /// <summary>"(UTC+01:00) Europe/Berlin" with the offset in force right now.</summary>
    public static string TimeZoneLabel(TimeZoneInfo zone)
    {
        var offset = zone.GetUtcOffset(DateTime.UtcNow);
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        return $"(UTC{sign}{offset.Duration():hh\\:mm}) {zone.Id.Replace('_', ' ')}";
    }

    public async Task<bool> SaveTimeZoneAsync()
    {
        ErrorMessage = null;
        SuccessMessage = null;

        if (!CanManageSettings)
        {
            ErrorMessage = Resources.Web_Settings_NoPermissionChange;
            return false;
        }

        var id = SelectedTimeZone?.Trim() ?? "";
        if (!ServerTimeProvider.IsUtcAlias(id) && !TimeZoneInfo.TryFindSystemTimeZoneById(id, out _))
        {
            ErrorMessage = R("Web_Settings_TimeZone_SaveFailed");
            return false;
        }

        try
        {
            await _config.SetAsync(ServerTimeProvider.ConfigKey, id);
            _logger.LogInformation("Server time zone changed to '{Zone}'", id);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save the server time zone");
            ErrorMessage = R("Web_Settings_TimeZone_SaveFailed");
            return false;
        }
    }

    // ── Save Region (single save button for language, date/time format and time zone) ──

    /// <summary>Saves language, date/time format, then the time zone; stops at the first failure so its error stays visible.</summary>
    public async Task<bool> SaveRegionAsync()
        => await SaveLanguageAsync() && await SaveDateFormatAsync() && await SaveTimeZoneAsync();

    // ── Save Language ──

    public async Task<bool> SaveLanguageAsync()
    {
        ErrorMessage = null;
        SuccessMessage = null;

        if (!CanManageSettings)
        {
            ErrorMessage = Resources.Web_Settings_NoPermissionChange;
            return false;
        }

        try
        {
            await _config.SetAsync("app.language", SelectedLanguage);
            ConfigLocalizationMiddleware.ApplyDefaultCulture(SelectedLanguage);

            _logger.LogInformation("Language changed to '{Lang}'", SelectedLanguage);
            SuccessMessage = Resources.Web_Settings_LanguageSaved;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save language setting");
            ErrorMessage = Resources.Web_Settings_LanguageSaveFailed;
            return false;
        }
    }

    // ── Save Date Format ──

    public async Task<bool> SaveDateFormatAsync()
    {
        ErrorMessage = null;
        SuccessMessage = null;

        if (!CanManageSettings)
        {
            ErrorMessage = Resources.Web_Settings_NoPermissionChange;
            return false;
        }

        try
        {
            await _config.SetAsync(DateFormatService.ConfigKey, SelectedDateFormat);
            await _config.SetAsync(DateFormatService.TimeConfigKey, SelectedTimeFormat);
            _dateFormat?.Apply(SelectedDateFormat, SelectedTimeFormat);

            _logger.LogInformation(
                "Date/time display format changed to '{Format}' / '{TimeFormat}'",
                SelectedDateFormat, SelectedTimeFormat);
            SuccessMessage = Resources.Web_Settings_DateFormatSaved;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save date format setting");
            ErrorMessage = Resources.Web_Settings_DateFormatSaveFailed;
            return false;
        }
    }
}
