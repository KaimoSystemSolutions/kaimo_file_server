using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Infrastructure.Persistence;
using Kaimo_File_Server.Infrastructure.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Configuration;

/// <summary>
/// The server time zone is a stored setting (all containers run in UTC). The
/// <see cref="ServerTimeProvider"/> hands it to every scheduler through
/// <see cref="TimeProvider.LocalTimeZone"/>; the reloader keeps it in sync across processes.
/// </summary>
public class ServerTimeZoneTests : DatabaseTestBase
{
    [Fact]
    public void Provider_defaults_to_utc()
        => Assert.Equal(TimeZoneInfo.Utc, new ServerTimeProvider().LocalTimeZone);

    [Fact]
    public void Provider_uses_the_applied_zone_for_local_now()
    {
        var provider = new ServerTimeProvider();
        provider.Apply("Europe/Berlin");

        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        Assert.Equal(berlin.Id, provider.LocalTimeZone.Id);
        var local = provider.GetLocalNow();
        Assert.Equal(berlin.GetUtcOffset(local.UtcDateTime), local.Offset);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Not/AZone")]
    public void Unknown_or_empty_zone_falls_back_to_utc(string? id)
    {
        var provider = new ServerTimeProvider();
        provider.Apply("Europe/Berlin");
        provider.Apply(id);
        Assert.Equal(TimeZoneInfo.Utc, provider.LocalTimeZone);
    }

    [Theory]
    [InlineData("Etc/UTC")]
    [InlineData("UTC")]
    [InlineData("utc0")]
    public void Utc_aliases_resolve_to_utc(string id)
        => Assert.Equal(TimeSpan.Zero, ServerTimeProvider.Resolve(id).BaseUtcOffset);

    [Fact]
    public async Task Reloader_applies_the_stored_zone()
    {
        var (provider, reloader, config) = Build();
        await config.SetAsync(ServerTimeProvider.ConfigKey, "America/New_York");

        await reloader.ApplyOnceAsync();

        Assert.Equal(TimeZoneInfo.FindSystemTimeZoneById("America/New_York").Id, provider.LocalTimeZone.Id);
    }

    [Fact]
    public async Task Reloader_uses_utc_when_nothing_is_stored()
    {
        var (provider, reloader, _) = Build();
        provider.Apply("Europe/Berlin");

        await reloader.ApplyOnceAsync();

        Assert.Equal(TimeZoneInfo.Utc, provider.LocalTimeZone);
    }

    [Fact]
    public async Task Reloader_picks_up_a_change_written_by_another_process()
    {
        var (provider, reloader, config) = Build();
        await config.SetAsync(ServerTimeProvider.ConfigKey, "Europe/Berlin");
        await reloader.ApplyOnceAsync();

        // Written through a separate repository (other process), so the local cache is stale.
        await using (var db = NewContext())
        {
            var row = await db.ConfigSettings.SingleAsync(s => s.Key == ServerTimeProvider.ConfigKey);
            row.Value = "Asia/Tokyo";
            await db.SaveChangesAsync();
        }
        await reloader.ApplyOnceAsync();

        Assert.Equal(TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo").Id, provider.LocalTimeZone.Id);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("UTC", false)]
    [InlineData("Etc/UTC", false)]
    [InlineData("UTC0", false)]
    [InlineData("Europe/Berlin", true)]
    public void Legacy_tz_variable_is_reported_only_when_it_names_another_zone(string? tz, bool warn)
        => Assert.Equal(warn, ServerTimeZoneReloader.IsIgnoredLegacyTz(tz));

    private (ServerTimeProvider, ServerTimeZoneReloader, IConfigRepository) Build()
    {
        var services = new ServiceCollection();
        services.AddMemoryCache();
        services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(DbFactory);
        services.AddScoped<IConfigRepository, ConfigRepository>();
        var sp = services.BuildServiceProvider();

        var provider = new ServerTimeProvider();
        var reloader = new ServerTimeZoneReloader(
            provider, sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<ServerTimeZoneReloader>.Instance);
        return (provider, reloader, sp.CreateScope().ServiceProvider.GetRequiredService<IConfigRepository>());
    }
}
