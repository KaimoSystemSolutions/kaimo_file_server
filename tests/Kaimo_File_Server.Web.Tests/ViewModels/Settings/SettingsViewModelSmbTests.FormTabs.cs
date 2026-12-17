using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using Kaimo_File_Server.Core.Services;
using Kaimo_File_Server.Core.Storage;
using Kaimo_File_Server.Web.Components.Pages.Settings.Components;
using Kaimo_File_Server.Web.Components.Shared;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.DynamicHelpers;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Settings;

/// <summary>
/// The settings tabs on screen: an edited value carries a mark, a switch turned off a red one
/// that the banner explains, and Discard brings back the stored values in the controls
/// themselves (the tab re-renders, not only its banner).
/// </summary>
public partial class SettingsViewModelSmbTests
{
    private static BunitContext TabContext(Harness h)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        ctx.Services.AddSingleton(new AssetProvider(env.Object));
        ctx.Services.AddSingleton(new DateFormatService(h.Config.Object));
        ctx.Services.AddSingleton(TimeProvider.System);
        ctx.ComponentFactories.AddStub<SearchExclusionsAdmin>();
        return ctx;
    }

    private static void Discard(IRenderedComponent<IComponent> cut) => cut.Find(".save-banner__discard").Click();

    private static bool BannerVisible(IRenderedComponent<IComponent> cut)
        => cut.Find(".save-banner-dock").ClassList.Contains("save-banner-dock--visible");

    private static void AssertClean(IRenderedComponent<IComponent> cut)
    {
        Assert.False(BannerVisible(cut));
        Assert.Empty(cut.FindAll(".unsaved-mark"));
        Assert.Empty(cut.FindAll("[class*='change-ring--']"));
    }

    [Fact]
    public async Task RegionTab_MarksEveryEdit_AndDiscardResetsTheControls()
    {
        var h = await LoadedSettingsHarness();
        (h.Vm.SelectedLanguage, h.Vm.SelectedDateFormat, h.Vm.SelectedTimeFormat) = ("de", "iso", DateFormatService.BrowserFormat);
        h.Vm.RegionBaseline.MarkSaved();
        using var ctx = TabContext(h);
        var cut = ctx.Render<RegionSettings>(p => p.Add(c => c.VM, h.Vm));
        AssertClean(cut);
        var language = h.Vm.SelectedLanguage;
        var zone = h.Vm.SelectedTimeZone;
        string Checked(string name) => cut.FindAll($"input[name='{name}']")
            .Select((input, i) => (input, i)).Single(x => x.input.HasAttribute("checked")).i.ToString();
        var (date, time) = (Checked("dateformat"), Checked("timeformat"));

        cut.FindAll("select")[0].Change(SettingsViewModel.AvailableLanguages.Keys.First(k => k != language));
        cut.FindAll("select")[1].Change("America/New_York");
        cut.FindAll("input[name='dateformat']").First(i => !i.HasAttribute("checked")).Change("on");
        cut.FindAll("input[name='timeformat']").First(i => !i.HasAttribute("checked")).Change("on");

        Assert.True(BannerVisible(cut));
        Assert.Equal(4, cut.FindAll(".unsaved-mark").Count);
        // The newly selected cards carry the outline.
        Assert.Equal(2, cut.FindAll(".dateformat-card.is-selected.change-ring--changed").Count);

        Discard(cut);

        AssertClean(cut);
        Assert.Equal(language, cut.FindAll("select")[0].GetAttribute("value"));
        Assert.Equal(zone, cut.FindAll("select")[1].GetAttribute("value"));
        Assert.Equal((date, time), (Checked("dateformat"), Checked("timeformat")));
    }

    /// <summary>The page asks about unsaved changes on every navigation, so the reload has to wait until the banner is clean.</summary>
    [Fact]
    public async Task RegionTab_ReloadsAfterSaving_WithoutUnsavedChanges()
    {
        var h = await LoadedSettingsHarness();
        (h.Vm.SelectedLanguage, h.Vm.SelectedDateFormat, h.Vm.SelectedTimeFormat) = ("de", "iso", DateFormatService.BrowserFormat);
        h.Vm.RegionBaseline.MarkSaved();
        using var ctx = TabContext(h);
        var guard = new UnsavedChangesGuard();
        var dirtyOnReload = new TaskCompletionSource<bool>();
        using var _ = ctx.Services.GetRequiredService<NavigationManager>().RegisterLocationChangingHandler(_ =>
        {
            dirtyOnReload.TrySetResult(guard.IsDirty);
            return ValueTask.CompletedTask;
        });
        var cut = ctx.Render<RegionSettings>(p => p.Add(c => c.VM, h.Vm).AddCascadingValue(guard));

        cut.FindAll("select")[1].Change("America/New_York");
        Assert.True(guard.IsDirty);
        cut.Find(".save-banner__save").Click();

        Assert.False(await dirtyOnReload.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ContextMenuTab_MarksCellsYellowOrRed_AndDiscardResetsTheMatrix()
    {
        var h = await LoadedSettingsHarness();
        // One cell of the shown category starts empty, so switching it on is a plain change.
        var id = h.Vm.OrderedCommands.First(c => h.Vm.IsCellOn(c.Id, ContextMenuScope.Folder)).Id;
        h.Vm.ToggleCell(id, ContextMenuScope.Folder);
        Assert.True(await h.Vm.SaveFormAsync(SettingsForm.ContextMenu));
        using var ctx = TabContext(h);
        var cut = ctx.Render<ContextMenuSettings>(p => p.Add(c => c.VM, h.Vm));
        AssertClean(cut);
        string Pressed() => string.Join(",", cut.FindAll(".ctx-cell .ctx-box").Select(b => b.GetAttribute("aria-pressed")));
        var before = Pressed();

        cut.FindAll(".ctx-cell .ctx-box").First(b => b.GetAttribute("aria-pressed") == "false").Click();
        Assert.Single(cut.FindAll(".ctx-cell .change-ring--changed"));
        Assert.Empty(cut.FindAll(".change-dot--off"));

        cut.FindAll(".ctx-cell .ctx-box").Last(b => b.GetAttribute("aria-pressed") == "true").Click();
        Assert.Single(cut.FindAll(".ctx-cell .change-ring--off"));
        Assert.Single(cut.FindAll(".save-banner__legend"));

        Discard(cut);

        AssertClean(cut);
        Assert.Equal(before, Pressed());
    }

    [Fact]
    public async Task ContextMenuTab_WholeCategoryOff_MarksItsHeaderRed()
    {
        var h = await LoadedSettingsHarness();
        using var ctx = TabContext(h);
        var cut = ctx.Render<ContextMenuSettings>(p => p.Add(c => c.VM, h.Vm));
        var scope = SettingsViewModel.ContextScopes.First(s => h.Vm.OrderedCommands.Any(c => h.Vm.IsCellOn(c.Id, s)));

        foreach (var command in h.Vm.OrderedCommands.Where(c => h.Vm.IsCellOn(c.Id, scope)).ToList())
            h.Vm.ToggleCell(command.Id, scope);
        cut.Render();

        Assert.Equal(ChangeMark.Off, h.Vm.ContextScopeMark(scope));
        Assert.Single(cut.FindAll(".ctx-col-toggle.change-ring--off"));
    }

    [Fact]
    public async Task ContextMenuTab_MovedCommand_IsMarked_AndDiscardRestoresTheOrder()
    {
        var h = await LoadedSettingsHarness();
        using var ctx = TabContext(h);
        var cut = ctx.Render<ContextMenuSettings>(p => p.Add(c => c.VM, h.Vm));
        List<string> Order() => cut.FindAll(".ctx-order-lab").Select(e => e.TextContent.Trim()).ToList();
        var before = Order();

        cut.FindAll(".ctx-order-item .btn-icon").Skip(1).First().Click(); // first command, one down

        Assert.NotEqual(before, Order());
        Assert.Equal(2, cut.FindAll(".ctx-order-item.change-ring--changed").Count); // both swapped places

        Discard(cut);

        AssertClean(cut);
        Assert.Equal(before, Order());
    }

    [Fact]
    public async Task PasswordTab_SwitchTurnedOff_IsRedAndExplained_AndDiscardResets()
    {
        var h = await LoadedSettingsHarness();
        h.Vm.PwPolicy.RequireDigit = true;
        await h.Vm.SaveFormAsync(SettingsForm.Security);
        var minLength = h.Vm.PwPolicy.MinLength.ToString();
        using var ctx = TabContext(h);
        var cut = ctx.Render<PasswordPolicySettings>(p => p.Add(c => c.VM, h.Vm));
        AssertClean(cut);
        IElement Digit() => cut.FindAll(".pw-rule input")[2];
        IElement Length() => cut.FindAll("input[type=number]")[0];

        Length().Change("20");
        Assert.Single(cut.FindAll(".unsaved-mark.change-dot--changed"));
        Assert.Empty(cut.FindAll(".save-banner__legend"));

        Digit().Change(false);
        Assert.Single(cut.FindAll(".unsaved-mark.unsaved-mark--off"));
        Assert.Single(cut.FindAll(".save-banner__legend"));

        Discard(cut);

        AssertClean(cut);
        Assert.Equal(minLength, Length().GetAttribute("value"));
        Assert.True(Digit().HasAttribute("checked"));
    }

    [Fact]
    public async Task SearchTab_EngineSwitchedOff_IsRed_TheOtherOneYellow()
    {
        var h = await LoadedSettingsHarness();
        using var ctx = TabContext(h);
        var cut = ctx.Render<SearchSettings>(p => p.Add(c => c.VM, h.Vm));
        AssertClean(cut);

        cut.FindAll(".service-row input")[1].Change(true); // local index on, Elasticsearch goes off

        Assert.Single(cut.FindAll(".service-row.change-ring--off"));
        Assert.Single(cut.FindAll(".service-row.change-ring--changed"));
        Assert.Single(cut.FindAll(".save-banner__legend"));

        Discard(cut);

        AssertClean(cut);
        Assert.True(cut.FindAll(".service-row input")[0].HasAttribute("checked"));
        Assert.False(cut.FindAll(".service-row input")[1].HasAttribute("checked"));
    }

    [Fact]
    public async Task CachingTab_MarksAndResets()
    {
        var h = await LoadedSettingsHarness();
        using var ctx = TabContext(h);
        var cut = ctx.Render<CloudAccessSettings>(p => p.Add(c => c.VM, h.Vm));
        var before = cut.Find("input").GetAttribute("value");

        cut.Find("input").Input("77");
        Assert.Single(cut.FindAll(".unsaved-mark"));

        Discard(cut);

        AssertClean(cut);
        Assert.Equal(before, cut.Find("input").GetAttribute("value"));
    }

    [Fact]
    public async Task LoggingTab_MarksAndResets()
    {
        var h = await LoadedSettingsHarness();
        using var ctx = TabContext(h);
        var cut = ctx.Render<LoggingSettings>(p => p.Add(c => c.VM, h.Vm));

        cut.Find("select").Change("Debug");
        Assert.Single(cut.FindAll(".unsaved-mark"));

        Discard(cut);

        AssertClean(cut);
        Assert.Equal("Warning", cut.Find("select").GetAttribute("value"));
    }

    [Fact]
    public async Task BackupTab_MarksAndResets()
    {
        var h = await LoadedSettingsHarness();
        h.Vm.BackupSettings.Enabled = true;
        h.Vm.BackupBaseline.MarkSaved();
        using var ctx = TabContext(h);
        var cut = ctx.Render<DatabaseBackupSettings>(p => p.Add(c => c.VM, h.Vm));
        var count = cut.Find("#backup-retention-count").GetAttribute("value");

        cut.Find("#backup-retention-count").Input("9");
        cut.Find(".service-row input").Change(false);
        Assert.Equal(2, cut.FindAll(".unsaved-mark").Count);
        Assert.Single(cut.FindAll(".service-row.change-ring--off"));

        Discard(cut);

        AssertClean(cut);
        Assert.Equal(count, cut.Find("#backup-retention-count").GetAttribute("value"));
        Assert.True(cut.Find(".service-row input").HasAttribute("checked"));
    }

    [Fact]
    public async Task StorageTab_RecycleDefault_SavesThroughTheBanner()
    {
        var h = new Harness(false, canManageSettings: true,
            systemInfo: SystemInfoWith(new StorageUsageInfo("/a", "/a", 1_000, 500, 500, true)).Object);
        h.Config.Setup(c => c.GetAsync(StoragePoolNaming.ConfigKey, It.IsAny<Dictionary<string, string>>())).ReturnsAsync([]);
        await h.Vm.LoadAsync();
        using var ctx = TabContext(h);
        var cut = ctx.Render<StorageSettings>(p => p.Add(c => c.VM, h.Vm));
        AssertClean(cut);
        Assert.Empty(cut.FindAll(".recycle-limits__actions"));

        cut.Find(".recycle-limits__number").Change("5");
        Assert.Single(cut.FindAll(".unsaved-mark"));
        Discard(cut);
        AssertClean(cut);
        Assert.True(string.IsNullOrEmpty(cut.Find(".recycle-limits__number").GetAttribute("value")));

        cut.Find(".recycle-limits__number").Change("5");
        cut.Find(".save-banner__save").Click();

        AssertClean(cut);
        Assert.Equal(5L << 20, h.Vm.RecycleGlobalMaxSizeBytes);
        Assert.Equal("5", cut.Find(".recycle-limits__number").GetAttribute("value"));
    }

    [Fact]
    public async Task FileServicesTab_OptionTurnedOff_IsMarkedRed()
    {
        var h = new Harness(canManageDataServices: true);
        await h.Vm.LoadAsync();
        h.Vm.WebDavRequireHttps = false;

        Assert.Equal(ChangeMark.Off, h.Vm.FileServiceMark(FileServiceField.WebDavRequireHttps));
        Assert.Equal(ChangeMark.None, h.Vm.FileServiceMark(FileServiceField.SmbMaxVersion));
        Assert.True(h.Vm.HasFileServiceSwitchedOff);
        Assert.Empty(h.Vm.FileServicesBeingSwitchedOff);

        h.Vm.DiscardFileServiceChanges();
        Assert.False(h.Vm.HasFileServiceSwitchedOff);
    }
}
