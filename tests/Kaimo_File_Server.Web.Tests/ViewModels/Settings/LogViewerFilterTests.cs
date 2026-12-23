using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.Logging;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services.Downloads;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Settings;

/// <summary>Area, debug, object and run filters of the log viewer.</summary>
public sealed class LogViewerFilterTests
{
    private static readonly LogObjectRef Repository = new(LogCorrelation.BackupRepository, Guid.NewGuid(), "B2");
    private static readonly LogObjectRef Job = new(LogCorrelation.BackupJob, Guid.NewGuid(), "Nightly");

    private readonly List<LogArchiveQuery> _queries = [];
    private readonly Mock<LogObjectCatalog> _catalog = new(null!);
    private List<LogArchiveEntry> _boundaries = [];
    private TimeSpan _readTime;

    private async Task<LogViewerViewModel> CreateAsync()
    {
        var reader = new Mock<ILogArchiveReader>();
        reader.Setup(r => r.GetSourcesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(["web", "host"]);
        reader.Setup(r => r.QueryAsync(It.IsAny<LogArchiveQuery>(), It.IsAny<CancellationToken>()))
            .Returns(async (LogArchiveQuery query, CancellationToken _) =>
            {
                _queries.Add(query);
                await Task.Delay(_readTime);
                return new LogArchiveQueryResult(query.EventIds is null ? [] : _boundaries, false);
            });
        _catalog.Setup(c => c.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync([Repository, Job]);

        var authentication = new Mock<AuthenticationStateProvider>();
        authentication.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(
            new(new System.Security.Claims.ClaimsIdentity([new(System.Security.Claims.ClaimTypes.Name, "tester")], "test"))));
        var contexts = new Mock<IUserContextFactory>();
        contexts.Setup(f => f.CreateByUsernameAsync("tester")).ReturnsAsync(
            new UserContext(new User(Guid.NewGuid(), "Tester", "tester", "hash", "hash"), [], [], []));
        var management = new Mock<IManagementAuthService>();
        management.Setup(a => a.HasGlobalPermissionAsync(It.IsAny<UserContext>(), ManagementPermission.ViewSystemLogs))
            .ReturnsAsync(true);

        var viewer = new LogViewerViewModel(reader.Object, new LogDownloadTokenService(new EphemeralDataProtectionProvider()),
            authentication.Object, contexts.Object, management.Object, _catalog.Object, NullLogger<LogViewerViewModel>.Instance);
        await viewer.InitializeAsync();
        await viewer.LoadObjectsAsync();
        _queries.Clear();
        return viewer;
    }

    private static LogArchiveEntry Boundary(
        Guid run, DateTimeOffset at, string operation, string? job = null, EventId eventId = default)
    {
        var context = new Dictionary<string, string>
        {
            [LogCorrelation.BackupRepository] = Repository.Id.ToString("D"),
            [LogCorrelation.NameKey(LogCorrelation.BackupRepository)] = Repository.Name,
            [LogCorrelation.Run] = run.ToString("D"), [LogCorrelation.Operation] = operation
        };
        if (job is not null)
            context[LogCorrelation.NameKey(LogCorrelation.BackupJob)] = job;
        return new LogArchiveEntry { Service = "web", TimestampUtc = at, Context = context, EventId = eventId.Id };
    }

    [Fact]
    public async Task Default_view_shows_all_levels_without_background_and_counts_no_filter()
    {
        var viewer = await CreateAsync();
        await viewer.RefreshAsync();

        var query = Assert.Single(_queries);
        Assert.Contains(LogLevel.Information, query.Levels!);
        Assert.False(query.IncludeBackground);
        Assert.Null(query.Context);
        Assert.Equal(0, viewer.ActiveFilterCount);
    }

    [Fact]
    public async Task Runs_of_the_picked_object_are_listed_once_per_run_newest_first()
    {
        var older = Guid.NewGuid();
        var newer = Guid.NewGuid();
        var start = new DateTimeOffset(2026, 12, 20, 2, 0, 0, TimeSpan.Zero);
        _boundaries =
        [
            Boundary(newer, start.AddHours(5), "maintenance"),
            Boundary(older, start.AddMinutes(3), "backup", "Nightly"),
            Boundary(older, start, "backup", "Nightly"),
        ];
        var viewer = await CreateAsync();
        viewer.SetAreaSelected(LogArea.System, true);
        viewer.SetSourceSelected("web", false);
        viewer.FilterDateUtc = viewer.FilterDateToUtc = new DateOnly(2026, 12, 20);

        viewer.SelectObject(Repository.Id);
        await viewer.RefreshAsync();

        Assert.Equal(
            [
                new LogRunRef(newer.ToString("D"), start.AddHours(5), "maintenance", null),
                new LogRunRef(older.ToString("D"), start, "backup", "Nightly"),
            ],
            viewer.Runs);
        // The run list ignores the other filters: it answers "which runs were there", not "which lines are shown".
        var runQuery = _queries.Single(q => q.EventIds is not null);
        Assert.Equal(["web", "host"], runQuery.Sources);
        Assert.Null(runQuery.Areas);
        Assert.Equal(Repository.Id.ToString("D"), runQuery.Context![LogCorrelation.BackupRepository]);
    }

    // A nightly run that crosses midnight belongs to both days, with its real start.
    [Fact]
    public async Task Runs_reaching_into_the_period_are_listed_with_their_real_start()
    {
        var crossing = Guid.NewGuid();
        var running = Guid.NewGuid();
        var dayBefore = Guid.NewGuid();
        var midnight = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
        _boundaries =
        [
            Boundary(crossing, midnight.AddMinutes(40), "backup", eventId: LogEvents.BackupRunFinished),
            Boundary(running, midnight.AddMinutes(-5), "backup", eventId: LogEvents.BackupRunStarted),
            Boundary(crossing, midnight.AddMinutes(-10), "backup", eventId: LogEvents.BackupRunStarted),
            Boundary(dayBefore, midnight.AddHours(-2), "backup", eventId: LogEvents.BackupRunFinished),
            Boundary(dayBefore, midnight.AddHours(-3), "backup", eventId: LogEvents.BackupRunStarted),
        ];
        var viewer = await CreateAsync();
        viewer.FilterDateUtc = viewer.FilterDateToUtc = new DateOnly(2026, 12, 20);
        viewer.SelectObject(Repository.Id);
        await viewer.RefreshAsync();

        Assert.Equal(
            [
                new LogRunRef(running.ToString("D"), midnight.AddMinutes(-5), "backup", null),
                new LogRunRef(crossing.ToString("D"), midnight.AddMinutes(-10), "backup", null),
            ],
            viewer.Runs);
        // The day before is read for the starts only; the list itself keeps the picked period.
        Assert.Equal(new DateOnly(2026, 12, 19), _queries.Single(q => q.EventIds is not null).UtcDate);
        Assert.Equal(new DateOnly(2026, 12, 20), _queries.Single(q => q.EventIds is null).UtcDate);
    }

    [Fact]
    public async Task Runs_count_as_loaded_only_for_the_picked_object_and_period()
    {
        var viewer = await CreateAsync();
        viewer.SelectObject(Repository.Id);
        Assert.False(viewer.RunsLoaded);
        await viewer.RefreshAsync();
        Assert.True(viewer.RunsLoaded);

        viewer.FilterDateUtc = new DateOnly(2026, 12, 1);
        Assert.False(viewer.RunsLoaded);
    }

    // A rare-match filter over a long period reads the whole archive; the live tick must not repeat
    // that back to back. Quick queries and refreshes asked for by the user are never held back.
    [Fact]
    public async Task Live_refresh_pauses_after_a_slow_query()
    {
        var viewer = await CreateAsync();
        await viewer.RefreshAsync();
        await viewer.LiveRefreshAsync();
        Assert.Equal(2, _queries.Count);

        _readTime = TimeSpan.FromMilliseconds(500);
        await viewer.RefreshAsync();
        await viewer.LiveRefreshAsync();
        Assert.Equal(3, _queries.Count);

        _readTime = TimeSpan.Zero;
        await viewer.RefreshAsync();
        await viewer.LiveRefreshAsync();
        Assert.Equal(5, _queries.Count);
    }

    // Toggling filters must not cost more than the one debounced list query.
    [Fact]
    public async Task Runs_are_read_again_only_for_another_object_or_period_or_on_reload()
    {
        var viewer = await CreateAsync();
        viewer.SelectObject(Repository.Id);
        await viewer.RefreshAsync();
        viewer.SetAreaSelected(LogArea.Backup, true);
        await viewer.RefreshAsync();
        await viewer.LiveRefreshAsync();
        Assert.Equal(1, _queries.Count(q => q.EventIds is not null));

        viewer.FilterDateUtc = new DateOnly(2026, 12, 1);
        await viewer.RefreshAsync();
        Assert.Equal(2, _queries.Count(q => q.EventIds is not null));

        await viewer.ReloadAsync();
        Assert.Equal(3, _queries.Count(q => q.EventIds is not null));
    }

    [Fact]
    public async Task Run_is_dropped_with_its_object_and_when_the_period_no_longer_contains_it()
    {
        var run = Guid.NewGuid();
        _boundaries = [Boundary(run, DateTimeOffset.UtcNow, "backup")];
        var viewer = await CreateAsync();
        viewer.SelectObject(Repository.Id);
        await viewer.RefreshAsync();
        viewer.SelectRun(run.ToString("D"));
        await viewer.RefreshAsync();
        Assert.Equal(run.ToString("D"), _queries[^1].Context![LogCorrelation.Run]);
        Assert.Equal(2, viewer.ActiveFilterCount);

        _boundaries = [];
        viewer.FilterDateUtc = viewer.FilterDateToUtc = new DateOnly(2026, 12, 1);
        await viewer.RefreshAsync();
        Assert.Null(viewer.SelectedRun);
        Assert.False(_queries[^1].Context!.ContainsKey(LogCorrelation.Run));

        viewer.SelectObject(Job.Id);
        viewer.SelectObject(null);
        await viewer.RefreshAsync();
        Assert.Null(_queries[^1].Context);
        Assert.Empty(viewer.Runs);
    }

    [Fact]
    public async Task Reset_returns_to_the_default_view()
    {
        var viewer = await CreateAsync();
        viewer.SetAreaSelected(LogArea.Sync, true);
        viewer.SetLevelSelected(LogLevel.Information, false);
        viewer.SelectObject(Job.Id);
        Assert.Equal(3, viewer.ActiveFilterCount);

        viewer.ResetPanelFilters();
        await viewer.RefreshAsync();

        Assert.Equal(0, viewer.ActiveFilterCount);
        Assert.Equal(viewer.Levels.Count, _queries[^1].Levels!.Count);
        Assert.Null(_queries[^1].Context);
        Assert.Empty(_queries[^1].Areas ?? []);
    }

    // The object list is a convenience: without the database the log itself must stay readable.
    [Fact]
    public async Task Failing_object_list_leaves_the_viewer_usable()
    {
        var viewer = await CreateAsync();
        _catalog.Setup(c => c.ListAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("db down"));

        await viewer.LoadObjectsAsync();
        await viewer.RefreshAsync();

        Assert.True(viewer.ObjectsUnavailable);
        Assert.Null(viewer.ErrorMessage);
        Assert.Single(_queries);
    }
}
