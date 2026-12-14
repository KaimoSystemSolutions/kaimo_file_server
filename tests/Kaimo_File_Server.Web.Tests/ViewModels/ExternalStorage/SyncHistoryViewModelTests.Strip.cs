using Bunit;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Web.Components.Pages.ExternalStorage.Components;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.ExternalStorage;

/// <summary>The rendered run strip (compact by default, facts on hover), the route in the page header
/// and the direction filter in the header of the change list.</summary>
public partial class SyncHistoryViewModelTests
{
    private BunitContext NewContext()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        ctx.Services.AddSingleton(new AssetProvider(env.Object));
        ctx.Services.AddSingleton(new DateFormatService(_config.Object));
        return ctx;
    }

    private static string T(string key) => Resources.ResourceManager.GetString("Web_SyncHistory_" + key)!;

    private static string[] BarTones(IRenderedComponent<SyncRunStrip> cut)
        => [.. cut.FindAll(".sync-run-bar").Select(bar => bar.ClassList.Single(name => name.StartsWith("sync-run-bar--"))[14..])];

    [Fact]
    public async Task The_strip_starts_compact_and_unfolds_dates_and_the_run_filter()
    {
        AddRun(60, Item("a.txt", SyncRunAction.Created));
        AddRun(5, Item("b.txt", SyncRunAction.Created));
        using var ctx = NewContext();
        var vm = await LoadedAsync();
        var cut = ctx.Render<SyncRunStrip>(p => p.Add(s => s.VM, vm));

        Assert.Empty(cut.FindAll(".sync-run-label"));
        Assert.Empty(cut.FindAll("input[type=checkbox]"));
        Assert.Equal("false", cut.Find(".sync-runs-toggle").GetAttribute("aria-expanded"));

        cut.Find(".sync-runs-toggle").Click();

        Assert.Equal("true", cut.Find(".sync-runs-toggle").GetAttribute("aria-expanded"));
        Assert.Equal(4, cut.FindAll(".sync-run-label").Count);   // day and time per run
        Assert.Single(cut.FindAll("input[type=checkbox]"));
    }

    [Fact]
    public async Task Bars_differ_by_colour_only_and_never_by_height()
    {
        AddRun(50, Item("a.txt", SyncRunAction.Created), Item("b.txt", SyncRunAction.Created));
        AddRun(40);
        AddRun(30, Failure("c.txt")).Status = SyncRunStatus.PartiallyFailed;
        AddRun(20, Failure("", operation: null)).Status = SyncRunStatus.Failed;
        AddRun(10, Item("d.txt", SyncRunAction.Created)).Status = SyncRunStatus.Cancelled;
        AddRun(5, Item("e.txt", SyncRunAction.Created)).Status = SyncRunStatus.Running;
        var vm = await LoadedAsync();
        await vm.SetOnlyRunsWithChangesAsync(false);
        using var ctx = NewContext();

        var cut = ctx.Render<SyncRunStrip>(p => p.Add(s => s.VM, vm));

        Assert.Equal(["changed", "idle", "warning", "failed", "cancelled", "running"], BarTones(cut));
        Assert.All(cut.FindAll(".sync-run-bar"), bar => Assert.False(bar.HasAttribute("style")));
    }

    [Fact]
    public async Task Hovering_a_run_names_its_changes_by_type()
    {
        var run = AddRun(5, Failure("a.txt"));
        (run.CreatedToLocal, run.CreatedToRemote, run.ChangedToRemote, run.FailureCount) = (100, 8, 23, 3);
        using var ctx = NewContext();
        var vm = await LoadedAsync();

        var cut = ctx.Render<SyncRunStrip>(p => p.Add(s => s.VM, vm));

        var tip = cut.Find("[role=tooltip]");
        Assert.Equal(tip.Id, cut.Find(".sync-run").GetAttribute("aria-describedby"));
        Assert.Equal(["3 " + T("Kind_Failed"), "108 " + T("Kind_Created"), "23 " + T("Kind_Changed")],
            tip.QuerySelectorAll(".sync-change").Select(chip => string.Join(' ', chip.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))));
    }

    [Theory]
    [InlineData(SyncRunStatus.Succeeded)]
    [InlineData(SyncRunStatus.PartiallyFailed)]
    [InlineData(SyncRunStatus.Failed)]
    [InlineData(SyncRunStatus.Cancelled)]
    public async Task The_status_on_hover_carries_an_icon_like_the_change_chips(SyncRunStatus status)
    {
        AddRun(5, Item("a.txt", SyncRunAction.Created)).Status = status;
        using var ctx = NewContext();
        var vm = await LoadedAsync();

        var cut = ctx.Render<SyncRunStrip>(p => p.Add(s => s.VM, vm));

        var badge = cut.Find(".sync-run-tip .status-badge");
        Assert.Equal(T("Status_" + status), badge.TextContent.Trim());
        Assert.Equal(cut.Find(".sync-run-tip .sync-change svg").GetAttribute("width"), badge.QuerySelector("svg")!.GetAttribute("width"));
        Assert.Null(badge.QuerySelector(".status-badge__dot"));
    }

    [Fact]
    public async Task The_direction_filter_sits_in_its_column_header()
    {
        AddRun(5,
            Item("down.txt", SyncRunAction.Created, SyncRunDirection.ToLocal),
            Item("up.txt", SyncRunAction.Created, SyncRunDirection.ToRemote));
        using var ctx = NewContext();
        var vm = await LoadedAsync();
        var cut = ctx.Render<SyncChangeTree>(p => p.Add(t => t.VM, vm));

        Assert.Empty(cut.FindAll("[role=menu]"));
        cut.Find(".sync-tree-filter").Click();

        Assert.Null(vm.SortColumn);   // the button does not sort the column it sits in
        Assert.Equal("true", cut.Find(".sync-tree-filter").GetAttribute("aria-expanded"));
        Assert.Equal([T("Direction_Both"), T("Direction_ToLocal"), T("Direction_ToRemote")],
            cut.FindAll("[role=menuitemradio]").Select(option => option.TextContent.Trim()));
        Assert.Equal(["true", "false", "false"], cut.FindAll("[role=menuitemradio]").Select(option => option.GetAttribute("aria-checked")));

        cut.FindAll("[role=menuitemradio]")[2].Click();

        Assert.Equal(["up.txt"], vm.Rows.Select(row => row.Path));
        Assert.Empty(cut.FindAll("[role=menu]"));
        Assert.Contains(T("Direction_ToRemote"), cut.Find(".sync-tree-filter").GetAttribute("aria-label"));
        Assert.Contains("sync-tree-filter--active", cut.Find(".sync-tree-filter").ClassList);

        cut.Find(".sync-tree-filter").Click();
        cut.FindAll("[role=menuitemradio]")[0].Click();

        Assert.Equal(2, vm.Rows.Length);
        Assert.DoesNotContain("sync-tree-filter--active", cut.Find(".sync-tree-filter").ClassList);
    }

    [Fact]
    public async Task Escape_closes_the_direction_menu()
    {
        AddRun(5, Item("a.txt", SyncRunAction.Created));
        using var ctx = NewContext();
        var vm = await LoadedAsync();
        var cut = ctx.Render<SyncChangeTree>(p => p.Add(t => t.VM, vm));
        cut.Find(".sync-tree-filter").Click();

        cut.Find("[role=menu]").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });

        Assert.Empty(cut.FindAll("[role=menu]"));
    }

    [Fact]
    public async Task Hovering_an_idle_run_or_one_without_details_says_so()
    {
        AddRun(10);
        AddRun(5).HasItemDetails = false;
        using var ctx = NewContext();
        var vm = await LoadedAsync();

        var cut = ctx.Render<SyncRunStrip>(p => p.Add(s => s.VM, vm));

        var tips = cut.FindAll("[role=tooltip]");
        Assert.Contains(T("NothingChanged"), tips[0].TextContent);
        Assert.Contains(T("NoDetails"), tips[1].TextContent);
    }

    [Theory]
    [InlineData(SyncMode.TwoWay, "both")]
    [InlineData(SyncMode.Push, "push")]
    [InlineData(SyncMode.Pull, "pull")]
    public void The_route_labels_both_ends_and_the_direction(SyncMode mode, string expected)
    {
        using var ctx = NewContext();
        var sync = new SyncRun { Mode = mode, LocalPath = "Projekte/2026", RemotePath = "", ConnectionName = "Nextcloud", ProviderId = "webdav" };

        var cut = ctx.Render<SyncRoute>(p => p.Add(r => r.Sync, sync).Add(r => r.ShareName, "Team"));

        var ends = cut.FindAll(".sync-route-end");
        Assert.Contains(T("Route_Local"), ends[0].TextContent);
        Assert.Contains("Team", ends[0].TextContent);
        Assert.Contains(string.Format(T("Route_Folder"), "Projekte/2026"), ends[0].TextContent);
        Assert.Contains(T("Route_Remote"), ends[1].TextContent);
        Assert.Contains("Nextcloud", ends[1].TextContent);
        Assert.Contains(T("Route_TopFolder"), ends[1].TextContent);
        Assert.Single(cut.FindAll(".sync-route-way--" + expected));
    }

    [Fact]
    public void The_route_of_a_removed_share_says_so()
    {
        using var ctx = NewContext();

        var cut = ctx.Render<SyncRoute>(p => p.Add(r => r.Sync, new SyncRun { ConnectionName = "NAS" }));

        Assert.Contains(T("Route_ShareGone"), cut.Find(".sync-route-end").TextContent);
    }
}
