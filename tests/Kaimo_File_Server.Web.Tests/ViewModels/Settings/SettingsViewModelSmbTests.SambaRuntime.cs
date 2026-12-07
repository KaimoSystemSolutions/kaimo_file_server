using Bunit;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Services.DataServices;
using Kaimo_File_Server.Web.Components.Pages.Settings.Components;
using Kaimo_File_Server.Web.DynamicHelpers;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Settings;

/// <summary>
/// SMB card runtime section: the Samba version the container reported through the bridge and
/// the "reset client caches" request that makes Samba disconnect every SMB session once.
/// </summary>
public partial class SettingsViewModelSmbTests
{
    private const long RequestedAtUnixMs = 1793474721584L;

    [Fact]
    public async Task LoadAsync_ReadsTheReportedSambaVersionAndLastCacheReset()
    {
        var h = new Harness(canManageDataServices: true);
        h.Config.Setup(c => c.GetFreshAsync(SmbConfigKeys.SambaVersionKey, It.IsAny<string>())).ReturnsAsync("4.24.9");
        h.Config.Setup(c => c.GetFreshAsync(SmbConfigKeys.CacheResetRequestedAtKey, It.IsAny<long>()))
            .ReturnsAsync(RequestedAtUnixMs);

        await h.Vm.LoadAsync();

        Assert.Equal("4.24.9", h.Vm.SambaVersion);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(RequestedAtUnixMs).UtcDateTime, h.Vm.SmbCacheResetRequestedAtUtc);
    }

    [Fact]
    public async Task LoadAsync_NothingReportedYet_LeavesVersionAndResetEmpty()
    {
        var h = new Harness(canManageDataServices: true);
        h.Config.Setup(c => c.GetFreshAsync(SmbConfigKeys.SambaVersionKey, It.IsAny<string>()))
            .ReturnsAsync((string _, string fallback) => fallback);

        await h.Vm.LoadAsync();

        Assert.Null(h.Vm.SambaVersion);
        Assert.Null(h.Vm.SmbCacheResetRequestedAtUtc);
    }

    [Fact]
    public async Task RefreshDataServiceStatusAsync_UnreadableSambaRuntime_StillRefreshesTheStatus()
    {
        // The version and the last reset are informational; failing to read them must not turn
        // the service status refresh (and the post-save poll that waits for it) into an error.
        var h = new Harness(canManageDataServices: true);
        await h.Vm.LoadAsync();
        foreach (var t in h.Toasts.Toasts.ToList()) h.Toasts.Remove(t.Id);
        h.Config.Setup(c => c.GetFreshAsync(DataServiceKeys.StatusKey("smb"), It.IsAny<string>())).ReturnsAsync("Running");
        h.Config.Setup(c => c.GetFreshAsync(SmbConfigKeys.SambaVersionKey, It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("database down"));

        var ok = await h.Vm.RefreshDataServiceStatusAsync();

        Assert.True(ok);
        Assert.Equal("Running", h.Vm.SmbStatus);
        Assert.Empty(h.Toasts.Toasts);
    }

    [Fact]
    public async Task RefreshDataServiceStatusAsync_UnreadableSambaRuntime_KeepsTheLastKnownValues()
    {
        var h = new Harness(canManageDataServices: true);
        h.Config.Setup(c => c.GetFreshAsync(SmbConfigKeys.SambaVersionKey, It.IsAny<string>())).ReturnsAsync("4.24.9");
        await h.Vm.LoadAsync();
        h.Config.Setup(c => c.GetFreshAsync(SmbConfigKeys.SambaVersionKey, It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("database down"));

        await h.Vm.RefreshDataServiceStatusAsync();

        Assert.Equal("4.24.9", h.Vm.SambaVersion);
    }

    [Fact]
    public async Task RequestSmbCacheResetAsync_StoresTheRequestTimeAndConfirms()
    {
        var h = new Harness(canManageDataServices: true);
        await h.Vm.LoadAsync();
        long stored = 0;
        h.Config.Setup(c => c.SetAsync(SmbConfigKeys.CacheResetRequestedAtKey, It.IsAny<long>()))
            .Callback<string, long>((_, v) => stored = v)
            .Returns(Task.CompletedTask);
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var ok = await h.Vm.RequestSmbCacheResetAsync();

        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert.True(ok);
        Assert.InRange(stored, before, after);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(stored).UtcDateTime, h.Vm.SmbCacheResetRequestedAtUtc);
        var toast = Assert.Single(h.Toasts.Toasts);
        Assert.Equal(ToastType.Success, toast.Type);
        Assert.Equal(Resources.Web_FileServices_SmbCacheResetRequested, toast.Text);
    }

    [Fact]
    public async Task RequestSmbCacheResetAsync_NeverGoesBackInTime()
    {
        // sync-config.sh applies every new value; a clock step back must still produce a new one.
        var h = new Harness(canManageDataServices: true);
        var future = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
        h.Config.Setup(c => c.GetFreshAsync(SmbConfigKeys.CacheResetRequestedAtKey, It.IsAny<long>())).ReturnsAsync(future);
        await h.Vm.LoadAsync();

        await h.Vm.RequestSmbCacheResetAsync();

        h.Config.Verify(c => c.SetAsync(SmbConfigKeys.CacheResetRequestedAtKey, future + 1), Times.Once);
    }

    [Fact]
    public async Task RequestSmbCacheResetAsync_WithoutPermission_IsDenied()
    {
        var h = new Harness(canManageDataServices: false, canManageSettings: true);
        await h.Vm.LoadAsync();
        foreach (var t in h.Toasts.Toasts.ToList()) h.Toasts.Remove(t.Id);

        var ok = await h.Vm.RequestSmbCacheResetAsync();

        Assert.False(ok);
        h.Config.Verify(c => c.SetAsync(SmbConfigKeys.CacheResetRequestedAtKey, It.IsAny<long>()), Times.Never);
        Assert.Equal(ToastType.Error, Assert.Single(h.Toasts.Toasts).Type);
    }

    [Fact]
    public async Task RequestSmbCacheResetAsync_StoreFailure_ReportsAnErrorInsteadOfThrowing()
    {
        var h = new Harness(canManageDataServices: true);
        await h.Vm.LoadAsync();
        h.Config.Setup(c => c.SetAsync(SmbConfigKeys.CacheResetRequestedAtKey, It.IsAny<long>()))
            .ThrowsAsync(new InvalidOperationException("database down"));

        var ok = await h.Vm.RequestSmbCacheResetAsync();

        Assert.False(ok);
        Assert.Null(h.Vm.SmbCacheResetRequestedAtUtc);
        var toast = Assert.Single(h.Toasts.Toasts);
        Assert.Equal(ToastType.Error, toast.Type);
        Assert.Equal(Resources.Web_FileServices_SmbCacheResetFailed, toast.Text);
    }

    // ─────────────────────────── SmbRuntimeSection component ───────────────────────────

    [Fact]
    public async Task SmbRuntimeSection_ShowsTheReportedVersion()
    {
        var h = new Harness(canManageDataServices: true);
        h.Config.Setup(c => c.GetFreshAsync(SmbConfigKeys.SambaVersionKey, It.IsAny<string>())).ReturnsAsync("4.24.9");
        await h.Vm.LoadAsync();

        using var ctx = RuntimeContext(h);
        var cut = ctx.Render<SmbRuntimeSection>(p => p.Add(c => c.VM, h.Vm));

        Assert.Equal("4.24.9", cut.Find(".smb-runtime__version").TextContent);
        Assert.Empty(cut.FindAll(".smb-runtime__unknown"));
    }

    [Fact]
    public async Task SmbRuntimeSection_WithoutReport_SaysNotReportedYet()
    {
        var h = new Harness(canManageDataServices: true);
        h.Config.Setup(c => c.GetFreshAsync(SmbConfigKeys.SambaVersionKey, It.IsAny<string>()))
            .ReturnsAsync((string _, string fallback) => fallback);
        await h.Vm.LoadAsync();

        using var ctx = RuntimeContext(h);
        var cut = ctx.Render<SmbRuntimeSection>(p => p.Add(c => c.VM, h.Vm));

        Assert.Equal(Resources.Web_FileServices_SambaVersionUnknown, cut.Find(".smb-runtime__unknown").TextContent);
    }

    [Fact]
    public async Task SmbRuntimeSection_ResetAsksFirstAndStoresOnlyAfterConfirmation()
    {
        var h = new Harness(canManageDataServices: true);
        await h.Vm.LoadAsync();
        using var ctx = RuntimeContext(h);
        var cut = ctx.Render<SmbRuntimeSection>(p => p.Add(c => c.VM, h.Vm));

        cut.Find(".smb-runtime__reset .btn-secondary").Click();
        Assert.Equal(Resources.Web_FileServices_SmbCacheResetTitle, cut.Find(".modal-title").TextContent);
        h.Config.Verify(c => c.SetAsync(SmbConfigKeys.CacheResetRequestedAtKey, It.IsAny<long>()), Times.Never);

        cut.Find(".modal-actions .btn-danger").Click();

        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".modal-dialog")), TimeSpan.FromSeconds(5));
        h.Config.Verify(c => c.SetAsync(SmbConfigKeys.CacheResetRequestedAtKey, It.IsAny<long>()), Times.Once);
        Assert.NotNull(h.Vm.SmbCacheResetRequestedAtUtc);
    }

    [Fact]
    public async Task SmbRuntimeSection_CancelStoresNothing()
    {
        var h = new Harness(canManageDataServices: true);
        await h.Vm.LoadAsync();
        using var ctx = RuntimeContext(h);
        var cut = ctx.Render<SmbRuntimeSection>(p => p.Add(c => c.VM, h.Vm));

        cut.Find(".smb-runtime__reset .btn-secondary").Click();
        cut.Find(".modal-actions .btn-secondary").Click();

        Assert.Empty(cut.FindAll(".modal-dialog"));
        h.Config.Verify(c => c.SetAsync(SmbConfigKeys.CacheResetRequestedAtKey, It.IsAny<long>()), Times.Never);
    }

    [Fact]
    public async Task SmbRuntimeSection_ResetIsUnavailableWhileSmbIsSwitchedOff()
    {
        var h = new Harness(canManageDataServices: true);
        h.Config.Setup(c => c.GetBoolAsync(DataServiceKeys.EnabledKey("smb"), It.IsAny<bool>())).ReturnsAsync(false);
        await h.Vm.LoadAsync();

        using var ctx = RuntimeContext(h);
        var cut = ctx.Render<SmbRuntimeSection>(p => p.Add(c => c.VM, h.Vm));

        Assert.True(cut.Find(".smb-runtime__reset .btn-secondary").HasAttribute("disabled"));
    }

    private static BunitContext RuntimeContext(Harness h)
    {
        var ctx = new BunitContext();
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        ctx.Services.AddSingleton(new AssetProvider(env.Object));
        ctx.Services.AddSingleton(new DateFormatService(h.Config.Object));
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        return ctx;
    }
}
