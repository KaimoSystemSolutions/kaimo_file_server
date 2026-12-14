using Bunit;
using Bunit.TestDoubles;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Components.Pages.ExternalStorage;
using Kaimo_File_Server.Web.Services.Files;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.ExternalStorage;

// The page's address: links name the sync, the address bar shows /external-storage/syncs/history
// and the sync travels in the browser's history entry.
public partial class SyncHistoryViewModelTests
{
    private const string HistoryStateFunction = "kaimoGlobalSearch.historyState";

    private BunitContext PageContext()
    {
        var env = new Mock<IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(new AssetProvider(env.Object));
        ctx.Services.AddSingleton(new DateFormatService(Mock.Of<IConfigRepository>()));
        ctx.Services.AddSingleton<ToastService>();
        ctx.Services.AddSingleton<FileSelectionCoordinator>();
        ctx.Services.AddSingleton(CreateVm());
        return ctx;
    }

    [Fact]
    public async Task Page_link_with_the_id_is_replaced_by_the_plain_address_and_still_shows_the_sync()
    {
        AddRun(5, Item("new.txt", SyncRunAction.Created));
        await using var ctx = PageContext();
        var nav = ctx.Services.GetRequiredService<NavigationManager>();

        var page = ctx.Render<SyncHistory>(p => p.Add(x => x.Id, _definition.Id));

        Assert.Equal("external-storage/syncs/history", nav.ToBaseRelativePath(nav.Uri));
        Assert.Equal(_definition.Id.ToString(), nav.HistoryEntryState);
        Assert.True(Assert.Single(ctx.Services.GetRequiredService<BunitNavigationManager>().History).Options.ReplaceHistoryEntry);

        page.Render(p => p.Add(x => x.Id, null)); // what the router does for the plain address

        Assert.Equal("Fotos", page.Find("h1").TextContent);
    }

    [Fact]
    public async Task Page_reload_restores_the_sync_from_the_browser_history_entry()
    {
        AddRun(5, Item("new.txt", SyncRunAction.Created));
        await using var ctx = PageContext();
        ctx.JSInterop.Setup<string?>(HistoryStateFunction).SetResult(_definition.Id.ToString());

        var page = ctx.Render<SyncHistory>();

        Assert.Equal("Fotos", page.Find("h1").TextContent);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"Query\":\"x\"}")]
    public async Task Page_without_a_known_sync_returns_to_the_sync_list(string? state)
    {
        await using var ctx = PageContext();
        ctx.JSInterop.Setup<string?>(HistoryStateFunction).SetResult(state);

        ctx.Render<SyncHistory>();

        var nav = ctx.Services.GetRequiredService<NavigationManager>();
        Assert.Equal("external-storage?tab=syncs", nav.ToBaseRelativePath(nav.Uri));
    }
}
