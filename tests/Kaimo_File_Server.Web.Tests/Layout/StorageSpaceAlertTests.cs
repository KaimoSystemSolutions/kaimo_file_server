using System.Globalization;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Storage;
using Kaimo_File_Server.Infrastructure.Services.Pools;
using Bunit;
using Kaimo_File_Server.Web.Components.Layout;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Layout;

/// <summary>
/// The admin free-space alert names the volume, the free space (in the UI language's number
/// format) and what "critical" means. It opens as a popup over the page, never pushing the
/// layout down; closed, it stays as a warning icon in the top bar and reopens on a new alert.
/// </summary>
public sealed class StorageSpaceAlertTests : IDisposable
{
    private readonly BunitContext _ctx = new();

    public StorageSpaceAlertTests()
    {
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        _ctx.Services.AddSingleton(new AssetProvider(env.Object));
    }

    public void Dispose() => _ctx.Dispose();

    private const long GiB = 1024L * 1024 * 1024;

    private static StorageVolumeState State(string name, bool system, DiskSpaceLevel level, long free)
        => new(new StorageVolume(name, "/data/" + name, system), new DiskSpaceStatus(level, free, 1000 * GiB));

    [Fact]
    public void Low_NamesThePoolAndTheFreeShare()
    {
        var text = StorageSpaceAlert.Message(State("pool01", false, DiskSpaceLevel.Low, 100 * GiB));

        Assert.Equal(string.Format(CultureInfo.CurrentCulture, Resources.Web_StorageAlert_Low, "pool01", "100 GB", 10), text);
    }

    [Fact]
    public void Critical_UsesTheBlockedWording()
        => Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, Resources.Web_StorageAlert_Critical, "pool01", "10 GB"),
            StorageSpaceAlert.Message(State("pool01", false, DiskSpaceLevel.Critical, 10 * GiB)));

    [Fact]
    public void CriticalSystemData_DoesNotClaimThatFilesAreRefused()
    {
        // Only pool writes are blocked; system data on its own disk blocks nothing.
        var text = StorageSpaceAlert.Message(State("kaimo-system", true, DiskSpaceLevel.Critical, 1 * GiB));

        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, Resources.Web_StorageAlert_CriticalSystemData, "1 GB"),
            text);
    }

    [Fact]
    public void SystemData_IsNamedAsSuch()
        => Assert.Contains(Resources.Web_StorageAlert_SystemData,
            StorageSpaceAlert.Message(State("kaimo-system", true, DiskSpaceLevel.Low, 100 * GiB)));

    [Fact]
    public void OnlyNonOkVolumes_AreShown_AndOnlyToAdmins()
    {
        IReadOnlyList<StorageVolumeState> volumes =
        [
            State("pool01", false, DiskSpaceLevel.Ok, 500 * GiB),
            State("pool02", false, DiskSpaceLevel.Critical, 10 * GiB),
        ];

        Assert.Equal(["pool02"], StorageSpaceAlert.Alerts(volumes, visible: true).Select(s => s.Volume.Name));
        Assert.Empty(StorageSpaceAlert.Alerts(volumes, visible: false));
    }

    [Fact]
    public void Low_IsShortWording_WithoutClosingPeriod()
    {
        var text = StorageSpaceAlert.Message(State("pool01", false, DiskSpaceLevel.Low, 100 * GiB));

        Assert.False(text.EndsWith('.'), text);
    }

    [Theory]
    [InlineData("de", "40,9 GB", "pool01 bald voll: noch 40,9 GB frei (4 %)")]
    [InlineData("en", "40.9 GB", "pool01 almost full: 40.9 GB free (4 %)")]
    public void Low_UsesTheUiLanguage_ForWordingAndDecimalSeparator(string culture, string size, string expected)
    {
        var (c, ui) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo(culture);
            var free = (long)(40.9 * GiB);

            var text = StorageSpaceAlert.Message(State("pool01", false, DiskSpaceLevel.Low, free));

            Assert.Contains(size, text);
            Assert.Equal(expected, text);
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (c, ui);
        }
    }

    private IRenderedComponent<StorageSpaceAlert> Render(IReadOnlyList<StorageVolumeState> volumes, bool visible = true)
        => _ctx.Render<StorageSpaceAlert>(p => p.Add(a => a.Visible, visible).Add(a => a.Volumes, volumes));

    [Fact]
    public void NoAlert_RendersNothing()
    {
        var cut = Render([State("pool01", false, DiskSpaceLevel.Ok, 500 * GiB)]);

        Assert.Empty(cut.FindAll(".storage-alert"));
    }

    [Fact]
    public void NotAdmin_RendersNothing()
    {
        var cut = Render([State("pool01", false, DiskSpaceLevel.Low, 10 * GiB)], visible: false);

        Assert.Empty(cut.FindAll(".storage-alert"));
    }

    [Fact]
    public void NewAlert_OpensAsPopup_NextToTheTopBarIcon()
    {
        var cut = Render([State("pool01", false, DiskSpaceLevel.Low, 10 * GiB)]);

        Assert.NotNull(cut.Find(".storage-alert-toggle"));
        var panel = cut.Find(".storage-alert-panel");
        Assert.Contains("pool01", panel.TextContent);
        Assert.Equal("/settings?tab=storage", panel.QuerySelector("a")!.GetAttribute("href"));
        // No page banner any more: nothing in the content flow pushes the page down.
        Assert.Empty(cut.FindAll(".warning-banner, .error-banner"));
    }

    [Fact]
    public void Close_KeepsOnlyTheIcon_WhichReopensThePopup()
    {
        var cut = Render([State("pool01", false, DiskSpaceLevel.Low, 10 * GiB)]);

        cut.Find(".storage-alert-close").Click();

        Assert.Empty(cut.FindAll(".storage-alert-panel"));
        Assert.Equal("false", cut.Find(".storage-alert-toggle").GetAttribute("aria-expanded"));

        cut.Find(".storage-alert-toggle").Click();

        Assert.NotNull(cut.Find(".storage-alert-panel"));
    }

    [Fact]
    public void Dismissed_StaysClosed_UntilTheLevelChanges()
    {
        var low = State("pool01", false, DiskSpaceLevel.Low, 10 * GiB);
        var cut = Render([low]);
        cut.Find(".storage-alert-close").Click();

        // Only the free bytes moved: still the same alert, stays closed.
        cut.Render(p => p.Add(a => a.Volumes, [State("pool01", false, DiskSpaceLevel.Low, 9 * GiB)]));
        Assert.Empty(cut.FindAll(".storage-alert-panel"));

        // Escalated to critical: opens again.
        cut.Render(p => p.Add(a => a.Volumes, [State("pool01", false, DiskSpaceLevel.Critical, 1 * GiB)]));
        Assert.NotNull(cut.Find(".storage-alert-panel"));
        Assert.Contains("storage-alert-toggle--critical", cut.Find(".storage-alert-toggle").ClassName);
    }

    [Theory]
    [InlineData("Web_StorageAlert_Title")]
    [InlineData("Web_StorageAlert_Low")]
    public void Keys_ExistInBothCultures(string key)
    {
        var en = Resources.ResourceManager.GetString(key, new CultureInfo("en"));
        var de = Resources.ResourceManager.GetString(key, new CultureInfo("de"));
        Assert.False(string.IsNullOrWhiteSpace(en));
        Assert.False(string.IsNullOrWhiteSpace(de));
        Assert.NotEqual(en, de);
    }
}
