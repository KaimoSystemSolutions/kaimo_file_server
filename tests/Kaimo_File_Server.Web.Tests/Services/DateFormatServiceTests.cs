using Kaimo_File_Server.Web.Services.Ui;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Services;

/// <summary>
/// The global date-display format maps each configured key to explicit date /
/// date-time patterns, and any unknown/blank value falls back to ISO (the default).
/// </summary>
public class DateFormatServiceTests
{
    [Theory]
    [InlineData("iso", "yyyy-MM-dd", "yyyy-MM-dd HH:mm")]
    [InlineData("american", "MM/dd/yyyy", "MM/dd/yyyy HH:mm")]
    [InlineData("european", "dd.MM.yyyy", "dd.MM.yyyy HH:mm")]
    [InlineData("EUROPEAN", "dd.MM.yyyy", "dd.MM.yyyy HH:mm")] // case-insensitive
    [InlineData("nonsense", "yyyy-MM-dd", "yyyy-MM-dd HH:mm")] // unknown → default
    [InlineData("", "yyyy-MM-dd", "yyyy-MM-dd HH:mm")]
    public void PatternFor_MapsKnownFormats_AndFallsBackToIso(
        string format, string expectedDate, string expectedDateTime)
    {
        var (date, dateTime) = DateFormatService.PatternFor(format);
        Assert.Equal(expectedDate, date);
        Assert.Equal(expectedDateTime, dateTime);
    }

    [Theory]
    [InlineData("24h", "HH:mm")]
    [InlineData("12h", "h:mm tt")]
    [InlineData("12H", "h:mm tt")] // case-insensitive
    [InlineData("nonsense", "HH:mm")] // unknown → default (24h)
    [InlineData("", "HH:mm")]
    public void TimePatternFor_MapsKnownFormats_AndFallsBackTo24h(string timeFormat, string expected)
        => Assert.Equal(expected, DateFormatService.TimePatternFor(timeFormat));

    // The pattern getters never touch the config repository, so no stub is needed.
    private static DateFormatService Service() => new(null!);

    [Fact]
    public void Format_UnixEpoch_IsUnknown_AndRendersNullText()
    {
        var service = Service();
        Assert.Equal("–", service.FormatDateTime(DateTime.UnixEpoch));
        Assert.Equal("–", service.FormatDate(DateTime.UnixEpoch));
        Assert.Equal("n/a", service.FormatDateTime(DateTime.UnixEpoch, "n/a"));
    }

    [Fact]
    public void Format_Null_RendersNullText()
    {
        var service = Service();
        Assert.Equal("–", service.FormatDateTime(null));
        Assert.Equal("–", service.FormatDate(null));
    }

    [Fact]
    public void Format_RealTimestamp_IsStillRendered_EvenOneSecondAfterEpoch()
    {
        var service = Service();
        var justAfterEpoch = DateTime.UnixEpoch.AddSeconds(1);
        Assert.Equal("1970-01-01 00:00", service.FormatDateTime(justAfterEpoch));
        Assert.Equal("1970-01-01", service.FormatDate(justAfterEpoch));
    }

    // ── Time zones: the server runs in UTC; the UI shows the browser's zone ──

    private static readonly DateTime SummerNoonUtc = new(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime WinterNoonUtc = new(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);

    private static DateFormatService ServiceIn(string serverZone)
    {
        var time = new Kaimo_File_Server.Infrastructure.Time.ServerTimeProvider();
        time.Apply(serverZone);
        return new DateFormatService(Moq.Mock.Of<Kaimo_File_Server.Infrastructure.Configuration.IConfigRepository>(), time);
    }

    [Fact]
    public void Without_a_browser_zone_the_server_zone_is_used()
    {
        var service = ServiceIn("Europe/Berlin");
        Assert.Equal("2026-07-01 14:00", service.FormatDateTime(SummerNoonUtc));
    }

    [Fact]
    public void Browser_zone_wins_and_follows_daylight_saving()
    {
        var service = ServiceIn("UTC");
        service.UseClientZone("Europe/Berlin");
        Assert.Equal("2026-07-01 14:00", service.FormatDateTime(SummerNoonUtc)); // CEST
        Assert.Equal("2026-01-15 13:00", service.FormatDateTime(WinterNoonUtc)); // CET
        Assert.Equal("Europe/Berlin", service.Zone.Id);
    }

    [Fact]
    public void Date_is_the_browser_day()
    {
        var service = ServiceIn("UTC");
        service.UseClientZone("Asia/Tokyo");
        Assert.Equal("2026-07-02", service.FormatDate(new DateTime(2026, 7, 1, 20, 0, 0, DateTimeKind.Utc)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Not/AZone")]
    public void Unknown_browser_zone_keeps_the_server_zone(string? zone)
    {
        var service = ServiceIn("Europe/Berlin");
        service.UseClientZone(zone);
        Assert.Equal("2026-07-01 14:00", service.FormatDateTime(SummerNoonUtc));
    }

    [Fact]
    public void Unspecified_kind_is_treated_as_utc()
    {
        var service = ServiceIn("Europe/Berlin");
        Assert.Equal("2026-07-01 14:00",
            service.FormatDateTime(DateTime.SpecifyKind(SummerNoonUtc, DateTimeKind.Unspecified)));
    }

    [Fact]
    public void Input_round_trips_between_browser_wall_clock_and_utc()
    {
        var service = ServiceIn("UTC");
        service.UseClientZone("America/New_York");
        var local = service.ToLocal(SummerNoonUtc);
        Assert.Equal(new DateTime(2026, 7, 1, 8, 0, 0), local);
        Assert.Equal(DateTimeKind.Unspecified, local.Kind);
        var utc = service.ToUtc(local);
        Assert.Equal(SummerNoonUtc, utc);
        Assert.Equal(DateTimeKind.Utc, utc.Kind);
    }

    [Fact]
    public void Input_inside_the_spring_gap_is_moved_past_it()
    {
        var service = ServiceIn("UTC");
        service.UseClientZone("Europe/Berlin");
        Assert.Equal(new DateTime(2026, 3, 29, 1, 30, 0, DateTimeKind.Utc),
            service.ToUtc(new DateTime(2026, 3, 29, 2, 30, 0)));
    }
}
