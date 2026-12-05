using System.Globalization;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Infrastructure.Time;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services.Ui;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Settings;

/// <summary>
/// The Region tab has a single save button that persists language and date/time
/// format together (the page then reloads so the new culture/format applies everywhere).
/// </summary>
public partial class SettingsViewModelSmbTests
{
    [Fact]
    public async Task SaveRegionAsync_PersistsLanguageDateAndTimeFormat()
    {
        var h = new Harness(canManageDataServices: false, canManageSettings: true);
        await h.Vm.LoadAsync();
        h.Vm.SelectedLanguage = "en";
        h.Vm.SelectedDateFormat = "american";
        h.Vm.SelectedTimeFormat = "12h";

        var (culture, uiCulture) = (CultureInfo.DefaultThreadCurrentCulture, CultureInfo.DefaultThreadCurrentUICulture);
        try
        {
            var ok = await h.Vm.SaveRegionAsync();

            Assert.True(ok);
            h.Config.Verify(c => c.SetAsync("app.language", "en"), Times.Once);
            h.Config.Verify(c => c.SetAsync(DateFormatService.ConfigKey, "american"), Times.Once);
            h.Config.Verify(c => c.SetAsync(DateFormatService.TimeConfigKey, "12h"), Times.Once);
        }
        finally
        {
            CultureInfo.DefaultThreadCurrentCulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = uiCulture;
        }
    }

    [Fact]
    public async Task SaveRegionAsync_LanguageFails_SkipsFormatAndKeepsError()
    {
        var h = new Harness(canManageDataServices: false, canManageSettings: true);
        await h.Vm.LoadAsync();
        h.Config.Setup(c => c.SetAsync("app.language", It.IsAny<string>())).ThrowsAsync(new IOException("db down"));

        var ok = await h.Vm.SaveRegionAsync();

        Assert.False(ok);
        Assert.NotNull(h.Vm.ErrorMessage);
        h.Config.Verify(c => c.SetAsync(DateFormatService.ConfigKey, It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task SaveRegionAsync_PersistsTheServerTimeZone()
    {
        var h = new Harness(canManageDataServices: false, canManageSettings: true);
        await h.Vm.LoadAsync();
        h.Vm.SelectedLanguage = "en";
        h.Vm.SelectedTimeZone = "Europe/Berlin";

        var (culture, uiCulture) = (CultureInfo.DefaultThreadCurrentCulture, CultureInfo.DefaultThreadCurrentUICulture);
        try
        {
            Assert.True(await h.Vm.SaveRegionAsync());
            h.Config.Verify(c => c.SetAsync(ServerTimeProvider.ConfigKey, "Europe/Berlin"), Times.Once);
        }
        finally
        {
            CultureInfo.DefaultThreadCurrentCulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = uiCulture;
        }
    }

    [Fact]
    public async Task SaveTimeZoneAsync_UnknownZone_IsRejected()
    {
        var h = new Harness(canManageDataServices: false, canManageSettings: true);
        await h.Vm.LoadAsync();
        h.Vm.SelectedTimeZone = "Not/AZone";

        Assert.False(await h.Vm.SaveTimeZoneAsync());
        Assert.NotNull(h.Vm.ErrorMessage);
        h.Config.Verify(c => c.SetAsync(ServerTimeProvider.ConfigKey, It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task LoadAsync_ReadsTheStoredServerTimeZone_DefaultUtc()
    {
        var h = new Harness(canManageDataServices: false, canManageSettings: true);
        await h.Vm.LoadAsync();
        Assert.Equal("UTC", h.Vm.SelectedTimeZone);

        h.Config.Setup(c => c.GetStringAsync(ServerTimeProvider.ConfigKey, It.IsAny<string>())).ReturnsAsync("America/New_York");
        await h.Vm.LoadAsync();
        Assert.Equal("America/New_York", h.Vm.SelectedTimeZone);
    }

    [Fact]
    public void AvailableTimeZones_StartWithUtc_AndContainTheSelected()
    {
        var zones = SettingsViewModel.TimeZoneOptions("Europe/Berlin");
        Assert.Equal("UTC", zones[0].Id);
        Assert.Contains(zones, z => z.Id == "Europe/Berlin");
        Assert.Equal(zones.Count, zones.Select(z => z.Id).Distinct().Count());
    }

    [Fact]
    public async Task SaveRegionAsync_WithoutPermission_IsDenied()
    {
        var h = new Harness(canManageDataServices: true);
        await h.Vm.LoadAsync();

        var ok = await h.Vm.SaveRegionAsync();

        Assert.False(ok);
        h.Config.Verify(c => c.SetAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }
}
