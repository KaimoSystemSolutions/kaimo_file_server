using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Services.Ui;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Services;

/// <summary>
/// Date/time display follows the browser by default ("browser" format: the patterns of the
/// browser's locale), the global setting can force a fixed format, and a user's own saved
/// preferences (date format, time format, time zone) win over both.
/// </summary>
public class DateFormatServicePreferencesTests
{
    private static readonly DateTime AfternoonUtc = new(2026, 12, 5, 14, 30, 0, DateTimeKind.Utc);

    private static DateFormatService Service(string format = "browser", string timeFormat = "browser")
    {
        var service = new DateFormatService(Mock.Of<IConfigRepository>());
        service.Apply(format, timeFormat);
        return service;
    }

    [Fact]
    public void Browser_is_the_default_for_date_and_time()
    {
        Assert.Equal("browser", DateFormatService.DefaultFormat);
        Assert.Equal("browser", DateFormatService.DefaultTimeFormat);
    }

    [Fact]
    public void Browser_format_uses_the_patterns_of_a_german_browser()
    {
        var service = Service();
        service.UseClientLocale("de-DE");
        Assert.Equal("05.12.2026 14:30", service.FormatDateTime(AfternoonUtc));
        Assert.Equal("05.12.2026", service.FormatDate(AfternoonUtc));
    }

    [Fact]
    public void Browser_format_uses_the_patterns_of_a_us_browser()
    {
        var service = Service();
        service.UseClientLocale("en-US");
        Assert.Equal("12/5/2026", service.FormatDate(AfternoonUtc));
        // ICU may put a narrow no-break space before the day period.
        Assert.Matches(@"^12/5/2026 2:30\s?PM$", service.FormatDateTime(AfternoonUtc).Replace(' ', ' '));
    }

    [Theory]
    [InlineData("browser", "de-DE", "05.12.")]
    [InlineData("browser", "en-US", "12/5")]
    [InlineData("browser", null, "12-05")]
    public void Day_and_month_follow_the_date_format_without_the_year(string format, string? locale, string expected)
    {
        var service = Service(format);
        service.UseClientLocale(locale);
        Assert.Equal(expected, service.FormatDayMonth(AfternoonUtc));
    }

    /// <summary>The pattern also parses typed times; ICU's narrow no-break space is on no keyboard.</summary>
    [Fact]
    public void Browser_time_pattern_of_a_us_browser_accepts_a_typed_time()
    {
        var service = Service();
        service.UseClientLocale("en-US");
        Assert.Equal(new TimeOnly(1, 30), TimeOnly.ParseExact("1:30 AM", service.TimePattern, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Browser_date_can_be_combined_with_a_fixed_time_format()
    {
        var service = Service("browser", "24h");
        service.UseClientLocale("en-US");
        Assert.Equal("12/5/2026 14:30", service.FormatDateTime(AfternoonUtc));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("xx-NOPE")]
    [InlineData("<script>")]
    public void Unknown_browser_locale_falls_back_to_iso_and_24h(string? locale)
    {
        var service = Service();
        service.UseClientLocale(locale);
        Assert.Equal("2026-12-05 14:30", service.FormatDateTime(AfternoonUtc));
    }

    [Fact]
    public void Fixed_global_format_ignores_the_browser_locale()
    {
        var service = Service("american", "24h");
        service.UseClientLocale("de-DE");
        Assert.Equal("12/05/2026 14:30", service.FormatDateTime(AfternoonUtc));
    }

    [Fact]
    public void User_preferences_win_over_the_global_formats()
    {
        var service = Service("iso", "24h");
        service.ApplyUserPreferences("european", "12h", null);
        Assert.Equal("05.12.2026 2:30 PM", service.FormatDateTime(AfternoonUtc));
        Assert.Equal("european", service.Current);
        Assert.Equal("12h", service.CurrentTime);
    }

    [Fact]
    public void User_preferences_survive_a_change_of_the_global_formats()
    {
        var service = Service("iso", "24h");
        service.ApplyUserPreferences("european", null, null);
        service.Apply("american", "12h");
        Assert.Equal("05.12.2026 2:30 PM", service.FormatDateTime(AfternoonUtc));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("nonsense", "99h")]
    public void Missing_or_unknown_user_preferences_keep_the_global_formats(string? date, string? time)
    {
        var service = Service("european", "24h");
        service.ApplyUserPreferences(date, time, null);
        Assert.Equal("05.12.2026 14:30", service.FormatDateTime(AfternoonUtc));
    }

    [Fact]
    public void User_may_pick_the_browser_format_while_the_global_one_is_fixed()
    {
        var service = Service("iso", "24h");
        service.UseClientLocale("de-DE");
        service.ApplyUserPreferences("browser", "browser", null);
        Assert.Equal("05.12.2026 14:30", service.FormatDateTime(AfternoonUtc));
    }

    [Fact]
    public void User_time_zone_wins_over_the_browser_zone()
    {
        var service = Service("iso", "24h");
        service.UseClientZone("America/New_York");
        service.ApplyUserPreferences(null, null, "Europe/Berlin");
        Assert.Equal("Europe/Berlin", service.Zone.Id);
        Assert.Equal("America/New_York", service.DefaultZone.Id);
        Assert.Equal("2026-12-05 15:30", service.FormatDateTime(AfternoonUtc));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Not/AZone")]
    public void Missing_or_unknown_user_time_zone_keeps_the_browser_zone(string? zone)
    {
        var service = Service("iso", "24h");
        service.UseClientZone("America/New_York");
        service.ApplyUserPreferences(null, null, zone);
        Assert.Equal("America/New_York", service.Zone.Id);
    }

    [Fact]
    public void Resolved_browser_patterns_are_shown_for_the_settings_preview()
    {
        var service = Service();
        service.UseClientLocale("de-DE");
        Assert.Equal("de-DE", service.ClientLocale);
        Assert.Equal("dd.MM.yyyy", service.ResolveDatePattern("browser").Replace("'", ""));
        Assert.Equal("HH:mm", service.ResolveTimePattern("browser").Replace("'", ""));
        Assert.Equal("MM/dd/yyyy", service.ResolveDatePattern("american"));
        Assert.Equal("h:mm tt", service.ResolveTimePattern("12h"));
    }
}
