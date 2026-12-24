using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Demo;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.Auditing;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services.Downloads;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Settings;

/// <summary>
/// The audit log page: Global admins only, filtered by period, actor, target and action, paged
/// without gaps, and a change of its own retention is itself recorded.
/// </summary>
public sealed class AuditLogViewModelTests : DatabaseTestBase
{
    private readonly User _admin = new(Guid.NewGuid(), "Admin", "admin", "hash", "nt");
    private readonly Mock<IManagementAuthService> _auth = new();
    private readonly ConfigRepository _config;
    private readonly AuditDownloadTicketStore _tickets = new();

    public AuditLogViewModelTests()
    {
        _config = new ConfigRepository(DbFactory, new MemoryCache(new MemoryCacheOptions()));
        GrantGlobalAdmin(true);
    }

    private AuditLogStore Store => new(DbFactory);

    private void GrantGlobalAdmin(bool granted)
        => _auth.Setup(a => a.HasGlobalPermissionAsync(It.IsAny<UserContext>(), ManagementPermission.FullAdmin)).ReturnsAsync(granted);

    private AuditLogViewModel ViewModel(IConfigRepository? config = null, IUserContextFactory? contexts = null) => new(
        Store, new AuditLog(Store, new DemoModeOptions(), NullLogger<AuditLog>.Instance), _tickets, AuthStateFor("admin"),
        contexts ?? UserContextFactoryFor(("admin", ContextFor(_admin))).Object, _auth.Object, config ?? _config, NullLogger<AuditLogViewModel>.Instance);

    private Task SeedAsync(int count, Func<int, DateTime> at) => Store.SaveAsync(Enumerable.Range(0, count).Select(i => new AuditEntry
    {
        AtUtc = at(i), ActorName = i % 2 == 0 ? "anna" : "bert", Action = AuditAction.AuditRetentionChanged,
        TargetType = AuditTargetType.Setting, TargetName = $"t{i}",
    }).ToList());

    [Fact]
    public async Task WithoutGlobalAdmin_ShowsAndChangesNothing()
    {
        await SeedAsync(1, _ => DateTime.UtcNow);
        GrantGlobalAdmin(false);
        var vm = ViewModel();

        await vm.InitializeAsync(TimeZoneInfo.Utc);
        vm.RetentionDays = 1;
        await vm.SaveRetentionAsync();
        await vm.RefreshAsync();

        Assert.False(vm.IsAuthorized);
        Assert.Empty(vm.Groups);
        Assert.Equal("", vm.CreateExportUrl("https://files.example.test/", AuditExportFormat.Csv));
        Assert.Equal(-1, await _config.GetFreshAsync(AuditRetentionService.ConfigKey, -1));
    }

    [Fact]
    public async Task PermissionRevokedWhileOpen_BlocksTheSave()
    {
        var vm = ViewModel();
        await vm.InitializeAsync(TimeZoneInfo.Utc);
        GrantGlobalAdmin(false);

        vm.RetentionDays = 1;
        await vm.SaveRetentionAsync();

        Assert.Equal(-1, await _config.GetFreshAsync(AuditRetentionService.ConfigKey, -1));
        Assert.True(vm.RetentionBaseline.IsDirty);
    }

    // A default shown instead of the stored days would be a wrong statement about when entries are deleted.
    [Theory]
    [InlineData("user")]
    [InlineData("retention")]
    public async Task Refresh_AfterAFailedOpening_LoadsWhatIsMissing(string failing)
    {
        var contexts = new Mock<IUserContextFactory>();
        var user = contexts.SetupSequence(c => c.CreateByUsernameAsync("admin"));
        if (failing == "user")
            user = user.ThrowsAsync(new InvalidOperationException("database down"));
        user.ReturnsAsync(ContextFor(_admin));
        var config = new Mock<IConfigRepository>();
        var days = config.SetupSequence(c => c.GetFreshAsync(AuditRetentionService.ConfigKey, It.IsAny<int>()));
        if (failing == "retention")
            days = days.ThrowsAsync(new InvalidOperationException("database down"));
        days.ReturnsAsync(30);
        var vm = ViewModel(config.Object, contexts.Object);

        await vm.InitializeAsync(TimeZoneInfo.Utc);
        Assert.NotNull(vm.ErrorMessage);
        Assert.False(vm.RetentionLoaded);

        await vm.RefreshAsync();

        Assert.Null(vm.ErrorMessage);
        Assert.True(vm.IsAuthorized);
        Assert.True(vm.RetentionLoaded);
        Assert.Equal(30, vm.RetentionDays);
        vm.RetentionDays = 90;
        Assert.True(vm.RetentionBaseline.IsDirty);
        // Once loaded, a refresh leaves an unsaved edit alone.
        await vm.RefreshAsync();
        Assert.Equal(90, vm.RetentionDays);
    }

    [Fact]
    public async Task Initialize_ShowsTheLastThirtyDays()
    {
        await SeedAsync(2, i => DateTime.UtcNow.AddDays(-40 * i));
        var vm = ViewModel();

        await vm.InitializeAsync(TimeZoneInfo.Utc);

        Assert.Equal(["t0"], vm.Groups.Select(e => e.TargetName));
        vm.From = null;
        await vm.RefreshAsync();
        Assert.Equal(["t0", "t1"], vm.Groups.Select(e => e.TargetName));
    }

    [Fact]
    public async Task TargetType_FiltersUntilTheTabIsOpenedAgain()
    {
        await SeedAsync(1, _ => DateTime.UtcNow);
        var vm = ViewModel();
        await vm.InitializeAsync(TimeZoneInfo.Utc);

        vm.TargetType = AuditTargetType.User;
        await vm.RefreshAsync();
        Assert.Empty(vm.Groups);

        await vm.InitializeAsync(TimeZoneInfo.Utc);
        Assert.Single(vm.Groups);
    }

    // Days are days of the viewer, and the end day is included completely.
    [Fact]
    public async Task Period_IsCutAtTheViewersMidnight()
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        DateTime[] times =
        [
            new(2026, 12, 9, 22, 59, 0, DateTimeKind.Utc),  // 23:59 on the 9th in Berlin
            new(2026, 12, 9, 23, 0, 0, DateTimeKind.Utc),   // 00:00 on the 10th
            new(2026, 12, 10, 22, 59, 0, DateTimeKind.Utc), // 23:59 on the 10th
            new(2026, 12, 10, 23, 0, 0, DateTimeKind.Utc),  // 00:00 on the 11th
        ];
        await SeedAsync(4, i => times[i]);
        var vm = ViewModel();
        await vm.InitializeAsync(berlin);

        vm.From = vm.To = new DateOnly(2026, 12, 10);
        await vm.RefreshAsync();

        Assert.Equal(["t2", "t1"], vm.Groups.Select(e => e.TargetName));
    }

    [Fact]
    public async Task ReversedPeriod_IsPutInOrder()
    {
        await SeedAsync(1, _ => new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc));
        var vm = ViewModel();
        await vm.InitializeAsync(TimeZoneInfo.Utc);

        (vm.From, vm.To) = (new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 8));
        await vm.RefreshAsync();

        Assert.Single(vm.Groups);
    }

    [Fact]
    public async Task Filters_NarrowTheList_AndReturnToTheFirstPage()
    {
        await SeedAsync(AuditLogViewModel.PageSize + 10, i => DateTime.UtcNow.AddMinutes(-i));
        var vm = ViewModel();
        await vm.InitializeAsync(TimeZoneInfo.Utc);
        await vm.NextPageAsync();
        Assert.Equal(2, vm.CurrentPage);

        vm.Actor = " Anna ";
        await vm.RefreshAsync();

        Assert.Equal(1, vm.CurrentPage);
        Assert.All(vm.Groups, g => Assert.Equal("anna", g.Newest.ActorName));
        Assert.False(vm.HasNextPage);
    }

    [Fact]
    public async Task Paging_GoesForthAndBack_WithoutGaps()
    {
        var size = AuditLogViewModel.PageSize;
        await SeedAsync(size * 2 + 1, i => DateTime.UtcNow.AddMinutes(-i));
        var vm = ViewModel();
        await vm.InitializeAsync(TimeZoneInfo.Utc);
        Assert.Equal((size, "t0", true, false), (vm.Groups.Count, vm.Groups[0].TargetName, vm.HasNextPage, vm.HasPreviousPage));

        // Entries that arrive meanwhile must not shift the next page.
        await SeedAsync(3, _ => DateTime.UtcNow.AddMinutes(1));
        await vm.NextPageAsync();
        Assert.Equal($"t{size}", vm.Groups[0].TargetName);
        await vm.NextPageAsync();
        Assert.Equal((1, false), (vm.Groups.Count, vm.HasNextPage));

        await vm.PreviousPageAsync();
        Assert.Equal((2, $"t{size}"), (vm.CurrentPage, vm.Groups[0].TargetName));
        await vm.PreviousPageAsync();
        Assert.Equal((1, false), (vm.CurrentPage, vm.HasPreviousPage));
    }

    // Hundreds of uploads must not push everything else off the page.
    [Fact]
    public async Task SimilarFileOperations_TakeOneRow()
    {
        await SeedAsync(3, i => DateTime.UtcNow.AddHours(-1 - i));
        await Store.SaveAsync([.. Enumerable.Range(0, 340).Select(i => new AuditEntry
        {
            AtUtc = DateTime.UtcNow.AddSeconds(-i), ActorName = "anna", Action = AuditAction.Created,
            TargetType = AuditTargetType.FileOrFolder, TargetId = "docs", TargetName = $"docs/Projekte/{i}.txt",
        })]);
        var vm = ViewModel();

        await vm.InitializeAsync(TimeZoneInfo.Utc);

        Assert.Equal([("docs/Projekte/", 340), ("t0", 1), ("t1", 1), ("t2", 1)], vm.Groups.Select(g => (g.TargetName, g.Objects)));
        Assert.False(vm.HasNextPage);
    }

    [Fact]
    public async Task SavingTheRetention_StoresIt_AndRecordsWhoChangedIt()
    {
        var vm = ViewModel();
        await vm.InitializeAsync(TimeZoneInfo.Utc);
        Assert.Equal(AuditRetentionService.DefaultDays, vm.RetentionDays);

        vm.RetentionDays = 90;
        await vm.SaveRetentionAsync();

        Assert.Equal(90, await _config.GetFreshAsync(AuditRetentionService.ConfigKey, -1));
        Assert.False(vm.RetentionBaseline.IsDirty);
        var entry = Assert.Single(vm.Groups).Newest;
        Assert.Equal((AuditAction.AuditRetentionChanged, AuditTargetType.Setting, AuditRetentionService.ConfigKey), (entry.Action, entry.TargetType, entry.TargetId));
        Assert.Equal(((Guid?)_admin.Id, "admin", (SecurityChannel?)SecurityChannel.Web, "365", "90"),
            (entry.ActorUserId, entry.ActorName, entry.Channel, entry.Before, entry.After));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(AuditRetentionService.MaxDays, true)]
    [InlineData(AuditRetentionService.MaxDays + 1, false)]
    public async Task Retention_IsLimited(int days, bool valid)
    {
        var vm = ViewModel();
        await vm.InitializeAsync(TimeZoneInfo.Utc);

        vm.RetentionDays = days;
        await vm.SaveRetentionAsync();

        Assert.Equal(valid, vm.RetentionError is null);
        Assert.Equal(valid ? days : -99, await _config.GetFreshAsync(AuditRetentionService.ConfigKey, -99));
    }

    // Shortening deletes entries for good, so it is confirmed; keeping longer is not.
    [Theory]
    [InlineData(365, 30, true)]
    [InlineData(0, 30, true)]
    [InlineData(365, 730, false)]
    [InlineData(365, 0, false)]
    public async Task ShorteningTheRetention_AsksFirst(int stored, int days, bool warns)
    {
        await _config.SetAsync(AuditRetentionService.ConfigKey, stored);
        var vm = ViewModel();
        await vm.InitializeAsync(TimeZoneInfo.Utc);

        vm.RetentionDays = days;

        Assert.Equal(warns, vm.RetentionWarnings().Count == 1);
    }

    [Fact]
    public async Task ExportUrl_CarriesTheFilterAndTheUser()
    {
        var vm = ViewModel();
        await vm.InitializeAsync(TimeZoneInfo.Utc);
        (vm.Actor, vm.To) = ("anna", new DateOnly(2026, 12, 10));

        var url = vm.CreateExportUrl("https://files.example.test/", AuditExportFormat.JsonLines);

        Assert.StartsWith("https://files.example.test/api/audit-log/download?token=", url);
        Assert.True(_tickets.TryConsume(url.Split("token=")[1], out var ticket));
        Assert.Equal((_admin.Id, AuditExportFormat.JsonLines, "anna"), (ticket!.UserId, ticket.Format, ticket.Query.Actor));
        Assert.Equal(new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc), ticket.Query.ToUtc);
    }
}
