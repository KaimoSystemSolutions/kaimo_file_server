using Bunit;
using Bunit.TestDoubles;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.Logging;
using Kaimo_File_Server.Web.Components.Pages.Settings.Components;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services.Downloads;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Pages;

public class LogViewerComponentTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    // Renders the real LogViewer against a mocked reader that honours the level
    // allow-list, then drives the level boxes of the filter panel exactly as a user would.
    [Fact]
    public void Levels_are_all_shown_by_default_and_toggle_the_visible_list()
    {
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, _ =>
        [
            new() { Sequence = 2, Level = LogLevel.Error, Service = "web", Message = "err-msg" },
            new() { Sequence = 1, Level = LogLevel.Information, Service = "web", Message = "info-msg" },
        ]);

        // Background noise is filtered by the reader, so Information is useful by default.
        cut.WaitForAssertion(() => Assert.Contains("info-msg", cut.Markup), Timeout);
        Assert.Contains("err-msg", cut.Markup);

        OpenPanel(cut);
        cut.Find(".log-filter-levels input").Change(false);
        cut.WaitForAssertion(() => Assert.DoesNotContain("info-msg", cut.Markup), Timeout);
        Assert.Contains("err-msg", cut.Markup);
    }

    // Regression: Sequence restarts at 1 on every process restart while Instance
    // (the container hostname) stays the same, so Information startup logs from
    // two restarts share Instance:Sequence. A duplicate @key used to throw in the
    // Blazor diff, kill the circuit and freeze the page on the old results.
    [Fact]
    public void Information_from_multiple_restarts_renders_without_duplicate_key_crash()
    {
        var day = new DateTimeOffset(2026, 9, 26, 8, 0, 0, TimeSpan.Zero);
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, _ =>
        [
            new() { TimestampUtc = day.AddHours(2), Sequence = 9, Level = LogLevel.Error, Service = "web", Instance = "3b0f4275a62e", Message = "err-msg" },
            new() { TimestampUtc = day.AddHours(1), Sequence = 5, Level = LogLevel.Information, Service = "web", Instance = "3b0f4275a62e", Message = "second-start" },
            new() { TimestampUtc = day, Sequence = 5, Level = LogLevel.Information, Service = "web", Instance = "3b0f4275a62e", Message = "first-start" },
        ]);
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("second-start", cut.Markup);
            Assert.Contains("first-start", cut.Markup);
        }, Timeout);
        Assert.Equal(3, cut.FindAll("details.log-row").Count);
    }

    // Regression: picking another day must replace the table with that day's rows,
    // including a day whose rows span several restarts of the same container.
    [Fact]
    public void Changing_the_date_loads_the_selected_days_entries()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var pastDay = new DateOnly(2026, 9, 20);
        var pastStart = new DateTimeOffset(2026, 9, 20, 7, 0, 0, TimeSpan.Zero);
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, query => query.UtcDate == pastDay
            ?
            [
                new() { TimestampUtc = pastStart.AddHours(3), Sequence = 5, Level = LogLevel.Warning, Service = "web", Instance = "3b0f4275a62e", Message = "past-restart-2" },
                new() { TimestampUtc = pastStart, Sequence = 5, Level = LogLevel.Warning, Service = "web", Instance = "3b0f4275a62e", Message = "past-restart-1" },
            ]
            : query.UtcDate == today
                ? [new() { TimestampUtc = DateTimeOffset.UtcNow, Sequence = 1, Level = LogLevel.Warning, Service = "web", Instance = "3b0f4275a62e", Message = "today-msg" }]
                : []);
        cut.WaitForAssertion(() => Assert.Contains("today-msg", cut.Markup), Timeout);

        cut.Find("input.log-date-input").Change("2026-09-20");

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("past-restart-2", cut.Markup);
            Assert.Contains("past-restart-1", cut.Markup);
            Assert.DoesNotContain("today-msg", cut.Markup);
        }, Timeout);
    }

    // A from/to range queries every day in between, not only a single day.
    [Fact]
    public void Picking_a_date_range_queries_from_and_to_day()
    {
        var from = new DateOnly(2026, 9, 18);
        var to = new DateOnly(2026, 9, 20);
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, query => query.UtcDate == from && query.UtcDateTo == to
            ? [new() { TimestampUtc = new DateTimeOffset(2026, 9, 19, 7, 0, 0, TimeSpan.Zero), Sequence = 1, Level = LogLevel.Warning, Service = "web", Message = "range-msg" }]
            : [new() { TimestampUtc = DateTimeOffset.UtcNow, Sequence = 2, Level = LogLevel.Warning, Service = "web", Message = "today-msg" }]);
        cut.WaitForAssertion(() => Assert.Contains("today-msg", cut.Markup), Timeout);

        cut.Find("input.log-date-from").Change("2026-09-18");
        cut.Find("input.log-date-to").Change("2026-09-20");

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("range-msg", cut.Markup);
            Assert.DoesNotContain("today-msg", cut.Markup);
        }, Timeout);
    }

    // Clearing the end day means "until now"; clearing both means all retained days.
    [Fact]
    public void Clearing_range_ends_opens_the_range()
    {
        var queries = new List<LogArchiveQuery>();
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, query => { lock (queries) queries.Add(query); return []; });
        cut.WaitForAssertion(() => Assert.NotEmpty(queries), Timeout);
        var today = queries[0].UtcDate;
        Assert.NotNull(today);
        Assert.Equal(today, queries[0].UtcDateTo);

        cut.Find("input.log-date-from").Change("2026-09-18");
        cut.Find("input.log-date-to").Change("");
        cut.WaitForAssertion(() => Assert.Contains(queries.ToArray(),
            q => q.UtcDate == new DateOnly(2026, 9, 18) && q.UtcDateTo == today), Timeout);

        cut.Find("input.log-date-from").Change("");
        cut.WaitForAssertion(() => Assert.Contains(queries.ToArray(),
            q => q.UtcDate is null && q.UtcDateTo is null), Timeout);
    }

    // The row truncates the message, so the expanded detail must repeat it in
    // full — also for plain entries that carry no exception or properties.
    [Fact]
    public void Expanded_row_repeats_the_full_message_for_every_entry()
    {
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, _ =>
        [
            new() { Sequence = 2, Level = LogLevel.Error, Service = "web", Message = "plain-msg" },
            new() { Sequence = 1, Level = LogLevel.Error, Service = "web", Message = "rich-msg", Exception = "boom" },
        ]);
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("details.log-row").Count), Timeout);

        var details = cut.FindAll(".log-row-detail .log-detail-message");
        Assert.Equal(2, details.Count);
        Assert.Equal("plain-msg", details[0].TextContent);
        Assert.Equal("rich-msg", details[1].TextContent);
        Assert.Empty(cut.FindAll("details.log-row--static"));
    }

    // Search and exclude share one row, search first; exclude is marked as a negative filter;
    // added prefixes render as "hidden" chips so their effect is obvious.
    [Fact]
    public void Exclude_filter_follows_search_and_marks_hidden_prefixes()
    {
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, _ => [new() { Sequence = 1, Level = LogLevel.Error, Service = "web", Message = "m" }]);
        cut.WaitForAssertion(() => cut.Find(".log-viewer-filters"), Timeout);

        var blocks = cut.FindAll(".log-viewer-filters > .log-text-filters > .log-filter-block").Select(b => b.ClassName).ToList();
        Assert.Equal(2, blocks.Count);
        Assert.True(blocks.FindIndex(c => c!.Contains("log-search-filter"))
                    < blocks.FindIndex(c => c!.Contains("log-exclude-filter")));
        Assert.NotNull(cut.Find(".log-exclude-filter .log-filter-label .log-exclude-icon"));

        cut.Find("input.log-exclude-input").Input("Request starting");
        cut.Find(".log-exclude-controls button").Click();

        cut.WaitForAssertion(() =>
        {
            var chip = cut.Find(".log-exclude-list .log-exclude-chip");
            Assert.NotNull(chip.QuerySelector(".log-exclude-icon"));
            Assert.Contains("Request starting", chip.TextContent);
            Assert.NotNull(cut.Find(".log-exclude-list .log-exclude-list-label"));
        }, Timeout);
    }

    // The object and run a line belongs to appear in its details next to the properties.
    [Fact]
    public void Row_details_show_the_correlation_context()
    {
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, _ =>
        [
            new()
            {
                Sequence = 1, Level = LogLevel.Error, Service = "host", Message = "sync failed",
                Context = new Dictionary<string, string>
                {
                    ["sync"] = "11111111-1111-1111-1111-111111111111",
                    ["sync.name"] = "Office NAS",
                    ["run"] = "33333333-3333-3333-3333-333333333333",
                }
            },
        ]);

        cut.WaitForAssertion(() => Assert.Contains("sync failed", cut.Markup), Timeout);
        var details = cut.Find("details.log-row dl").TextContent;
        Assert.Contains("sync.name", details);
        Assert.Contains("Office NAS", details);
        Assert.Contains("33333333-3333-3333-3333-333333333333", details);
    }

    [Fact]
    public void Row_key_distinguishes_restarts_with_the_same_sequence()
    {
        var first = new LogArchiveEntry { Service = "web", Instance = "i", Sequence = 5, TimestampUtc = DateTimeOffset.UnixEpoch };
        var second = new LogArchiveEntry { Service = "web", Instance = "i", Sequence = 5, TimestampUtc = DateTimeOffset.UnixEpoch.AddSeconds(1) };
        Assert.NotEqual(LogViewerViewModel.RowKey(first), LogViewerViewModel.RowKey(second));
    }

    // -- Filter panel --

    [Fact]
    public void Background_is_hidden_until_debug_mode_is_switched_on()
    {
        var queries = new List<LogArchiveQuery>();
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, query => { lock (queries) queries.Add(query); return []; });
        cut.WaitForAssertion(() => Assert.Contains(queries.ToArray(), q => !q.IncludeBackground), Timeout);
        Assert.DoesNotContain(queries.ToArray(), q => q.IncludeBackground);

        cut.Find(".log-debug-toggle input").Change(true);

        cut.WaitForAssertion(() => Assert.Contains(queries.ToArray(), q => q.IncludeBackground), Timeout);
    }

    [Fact]
    public void Debug_mode_is_explained_by_an_info_button()
    {
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, _ => []);

        cut.WaitForAssertion(() => Assert.Contains(Resources.Web_Settings_LogViewer_DebugModeTitle,
            cut.Find(".log-debug-toggle .info-btn__tip").TextContent), Timeout);
        // One explanation, not a second native tooltip on top of it.
        Assert.Null(cut.Find(".log-debug-toggle").GetAttribute("title"));
    }

    // The open panel shows the picked filters itself. A chip row appearing above the list at the
    // first pick would push the panel and the list down under the pointer.
    [Fact]
    public void Panel_opens_beside_the_list_and_a_picked_area_becomes_a_removable_chip_once_it_is_closed()
    {
        var queries = new List<LogArchiveQuery>();
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, query => { lock (queries) queries.Add(query); return []; });
        cut.WaitForAssertion(() => cut.Find(".log-filter-toggle"), Timeout);
        Assert.Empty(cut.FindAll(".log-filter-panel"));
        Assert.Empty(cut.FindAll(".log-filter-chip"));

        OpenPanel(cut);
        Assert.Equal("true", cut.Find(".log-filter-toggle").GetAttribute("aria-expanded"));
        Assert.NotEmpty(cut.FindAll(".log-table"));
        cut.FindAll(".log-filter-areas input")[(int)LogArea.Sync].Change(true);

        cut.WaitForAssertion(() => Assert.Contains(queries.ToArray(), q => q.Areas?.SequenceEqual([LogArea.Sync]) == true), Timeout);
        Assert.Empty(cut.FindAll(".log-filter-chips"));

        ClosePanel(cut);
        Assert.Single(cut.FindAll(".log-filter-chip"));
        lock (queries) queries.Clear();
        cut.InvokeAsync(() => cut.Find(".log-filter-chip button").Click());

        cut.WaitForAssertion(() => Assert.Contains(queries.ToArray(), q => q.Areas is null or { Count: 0 }), Timeout);
        Assert.Empty(cut.FindAll(".log-filter-chip"));
    }

    [Fact]
    public void Picking_an_object_and_a_run_filters_by_both_and_shows_chips()
    {
        var sync = new LogObjectRef(LogCorrelation.Sync, Guid.NewGuid(), "Office NAS");
        var run = Guid.NewGuid().ToString("D");
        var queries = new List<LogArchiveQuery>();
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, query =>
        {
            lock (queries) queries.Add(query);
            return query.EventIds is null ? [] :
            [
                new()
                {
                    Sequence = 1, Service = "web", Level = LogLevel.Information, TimestampUtc = DateTimeOffset.UtcNow,
                    Context = new Dictionary<string, string> { ["sync"] = sync.Id.ToString("D"), ["run"] = run, ["operation"] = "push" }
                }
            ];
        }, sync);
        cut.WaitForAssertion(() => cut.Find(".log-filter-toggle"), Timeout);
        OpenPanel(cut);
        Assert.NotNull(cut.Find(".log-filter-run select").GetAttribute("disabled"));

        cut.WaitForAssertion(() =>
        {
            cut.Find(".log-filter-object .principal-picker-trigger").Click();
            cut.Find(".principal-picker-row").Click();
        }, Timeout);
        cut.WaitForAssertion(() => Assert.Contains(run, cut.Find(".log-filter-run select").InnerHtml), Timeout);
        cut.InvokeAsync(() => cut.Find(".log-filter-run select").Change(run));

        cut.WaitForAssertion(() => Assert.Contains(queries.ToArray(), q => q.EventIds is null
            && q.Context is { Count: 2 } c && c["sync"] == sync.Id.ToString("D") && c["run"] == run), Timeout);
        ClosePanel(cut);
        Assert.Equal(2, cut.FindAll(".log-filter-chip").Count);
        Assert.Contains("Office NAS", cut.FindAll(".log-filter-chip")[0].TextContent);

        // Removing the object also removes its run: a run without its object makes no sense.
        cut.InvokeAsync(() => cut.FindAll(".log-filter-chip button")[0].Click());
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".log-filter-chip")), Timeout);
    }

    // Until the archive was read nobody knows whether there are runs, so the panel must not claim there are none.
    [Fact]
    public void Missing_runs_are_reported_only_after_they_were_read()
    {
        var sync = new LogObjectRef(LogCorrelation.Sync, Guid.NewGuid(), "Office NAS");
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, _ => [], sync);
        OpenPanel(cut);

        cut.WaitForAssertion(() =>
        {
            cut.Find(".log-filter-object .principal-picker-trigger").Click();
            cut.Find(".principal-picker-row").Click();
        }, Timeout);

        Assert.Equal(Resources.Web_Settings_LogViewer_Updating, cut.Find(".log-filter-run .form-hint").TextContent);
        cut.WaitForAssertion(() => Assert.Equal(
            Resources.Web_Settings_LogViewer_RunNone, cut.Find(".log-filter-run .form-hint").TextContent), Timeout);
    }

    // -- Download dialog --

    [Fact]
    public void Download_dialog_offers_scopes_and_downloads_the_picked_format()
    {
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, _ => []);
        OpenDownload(cut);

        var scopes = cut.FindAll(".log-download-dialog .choice-card input");
        Assert.Equal(3, scopes.Count);
        Assert.True(scopes[0].HasAttribute("checked"));
        // No object is picked in the filter, so there is nothing to narrow to.
        Assert.True(scopes[2].HasAttribute("disabled"));
        Assert.Contains(Resources.Web_Settings_LogViewer_DownloadObjectMissing, cut.Find(".log-download-dialog").TextContent);

        cut.FindAll(".log-download-dialog .choice-card input")[1].Change(true);
        cut.FindAll(".log-download-dialog .toggle-btn")[1].Click();
        Assert.Equal("true", cut.FindAll(".log-download-dialog .toggle-btn")[1].GetAttribute("aria-checked"));
        cut.Find(".log-download-dialog .btn-primary").Click();

        var navigation = ctx.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        Assert.Contains("/api/system-logs/download?token=", navigation.Uri);
        Assert.EndsWith("&format=ndjson", navigation.Uri);
        Assert.Empty(cut.FindAll(".log-download-dialog"));
    }

    [Fact]
    public void Download_dialog_closes_without_downloading()
    {
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, _ => []);
        var navigation = ctx.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var before = navigation.Uri;

        OpenDownload(cut);
        cut.Find(".log-download-dialog .btn-secondary").Click();
        Assert.Empty(cut.FindAll(".log-download-dialog"));

        OpenDownload(cut);
        cut.Find(".log-download-dialog").KeyDown("Escape");
        Assert.Empty(cut.FindAll(".log-download-dialog"));
        Assert.Equal(before, navigation.Uri);
    }

    [Fact]
    public void Download_dialog_names_the_picked_object()
    {
        var sync = new LogObjectRef(LogCorrelation.Sync, Guid.NewGuid(), "Office NAS");
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, _ => [], sync);
        cut.WaitForAssertion(() => cut.Find(".log-filter-toggle"), Timeout);
        OpenPanel(cut);
        cut.WaitForAssertion(() =>
        {
            cut.Find(".log-filter-object .principal-picker-trigger").Click();
            cut.Find(".principal-picker-row").Click();
        }, Timeout);

        OpenDownload(cut);

        var card = cut.FindAll(".log-download-dialog .choice-card")[2];
        Assert.Contains("Office NAS", card.TextContent);
        Assert.False(card.QuerySelector("input")!.HasAttribute("disabled"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Download_dialog_sorts_by_time_unless_grouping_is_picked(bool byTime)
    {
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, _ => []);
        OpenDownload(cut);
        var order = "[aria-labelledby=log-download-order] .toggle-btn";
        Assert.Equal(
            [Resources.Web_Settings_LogViewer_DownloadByTime, Resources.Web_Settings_LogViewer_DownloadByService],
            cut.FindAll(order).Select(button => button.TextContent.Trim()));
        Assert.Equal(["true", "false"], cut.FindAll(order).Select(button => button.GetAttribute("aria-checked")));
        Assert.Contains(Resources.Web_Settings_LogViewer_DownloadByTimeHelp, cut.Find(".log-download-dialog").TextContent);

        if (!byTime)
        {
            cut.FindAll(order)[1].Click();
            Assert.Equal(["false", "true"], cut.FindAll(order).Select(button => button.GetAttribute("aria-checked")));
            Assert.Contains(Resources.Web_Settings_LogViewer_DownloadByServiceHelp, cut.Find(".log-download-dialog").TextContent);
        }
        cut.Find(".log-download-dialog .btn-primary").Click();

        var uri = ctx.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri;
        var token = Uri.UnescapeDataString(uri.Split("token=")[1].Split('&')[0]);
        Assert.True(ctx.Services.GetRequiredService<LogDownloadTokenService>().TryConsume(token, out var query, out _));
        Assert.Equal(byTime, query.OrderByTime);
    }

    // The query puts a reversed range in order, so the dialog has to name it the same way.
    [Fact]
    public void Download_dialog_shows_a_reversed_range_in_order()
    {
        using var ctx = new BunitContext();
        var cut = RenderViewer(ctx, _ => []);
        cut.WaitForAssertion(() => cut.Find("input.log-date-from"), Timeout);
        cut.Find("input.log-date-from").Change("2026-09-20");
        cut.Find("input.log-date-to").Change("2026-09-18");

        OpenDownload(cut);

        Assert.Contains("2026-09-18 – 2026-09-20", cut.Find(".log-download-dialog .modal-text").TextContent);
    }

    private static void OpenDownload(IRenderedComponent<LogViewer> cut)
    {
        cut.WaitForAssertion(() => cut.Find(".log-download"), Timeout);
        cut.Find(".log-download").Click();
        cut.WaitForAssertion(() => cut.Find(".log-download-dialog"), Timeout);
    }

    private static void OpenPanel(IRenderedComponent<LogViewer> cut)
    {
        cut.WaitForAssertion(() => cut.Find(".log-filter-toggle"), Timeout);
        cut.Find(".log-filter-toggle").Click();
        cut.WaitForAssertion(() => cut.Find(".log-filter-panel"), Timeout);
    }

    private static void ClosePanel(IRenderedComponent<LogViewer> cut)
    {
        cut.Find(".log-filter-toggle").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".log-filter-panel")), Timeout);
    }

    // The mocked reader applies the level allow-list itself; the callback decides
    // which rows exist for a given query (e.g. per UtcDate).
    private static IRenderedComponent<LogViewer> RenderViewer(
        BunitContext ctx,
        Func<LogArchiveQuery, List<LogArchiveEntry>> entries,
        params LogObjectRef[] objects)
    {
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        ctx.Services.AddSingleton(new Kaimo_File_Server.Web.Services.Ui.AssetProvider(env.Object));
        var catalog = new Mock<LogObjectCatalog>(null!);
        catalog.Setup(c => c.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(objects);

        var reader = new Mock<ILogArchiveReader>();
        reader.Setup(r => r.GetSourcesAsync(It.IsAny<CancellationToken>()))
              .ReturnsAsync(new[] { "web" });
        reader.Setup(r => r.QueryAsync(It.IsAny<LogArchiveQuery>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync((LogArchiveQuery query, CancellationToken _) =>
              {
                  var all = entries(query);
                  var filtered = query.Levels is null
                      ? all
                      : all.Where(e => query.Levels.Contains(e.Level)).ToList();
                  return new LogArchiveQueryResult(filtered, false);
              });

        var authz = ctx.AddAuthorization();
        authz.SetAuthorized("tester");

        var userContext = new UserContext(
            new User(Guid.NewGuid(), "Tester", "tester", "hash", "hash"), [], [], []);
        var userContextFactory = new Mock<IUserContextFactory>();
        userContextFactory.Setup(f => f.CreateByUsernameAsync("tester")).ReturnsAsync(userContext);

        var managementAuth = new Mock<IManagementAuthService>();
        managementAuth
            .Setup(a => a.HasGlobalPermissionAsync(It.IsAny<UserContext>(), ManagementPermission.ViewSystemLogs))
            .ReturnsAsync(true);

        var tokens = new LogDownloadTokenService(new EphemeralDataProtectionProvider());
        ctx.Services.AddSingleton(tokens);

        ctx.Services.AddSingleton(new Kaimo_File_Server.Web.Services.Ui.DateFormatService(Mock.Of<Kaimo_File_Server.Infrastructure.Configuration.IConfigRepository>()));
        ctx.Services.AddScoped(sp => new LogViewerViewModel(
            reader.Object,
            tokens,
            sp.GetRequiredService<AuthenticationStateProvider>(),
            userContextFactory.Object,
            managementAuth.Object,
            catalog.Object,
            NullLogger<LogViewerViewModel>.Instance));

        return ctx.Render<LogViewer>();
    }
}
