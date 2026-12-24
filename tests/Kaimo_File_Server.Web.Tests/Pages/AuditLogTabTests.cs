using System.Text.RegularExpressions;
using System.Xml.Linq;
using Bunit;
using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Security.Demo;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.Auditing;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Components.Pages.Settings;
using Kaimo_File_Server.Web.Components.Pages.Settings.Components;
using Kaimo_File_Server.Web.Components.Search;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services.Downloads;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Pages;

/// <summary>Settings → Audit log: rendering, access gates and complete translations.</summary>
public sealed class AuditLogTabTests : DatabaseTestBase
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly UserContext _actor = ContextFor(new User(Guid.NewGuid(), "Admin", "admin", "hash", "nt"));
    private readonly Mock<IManagementAuthService> _auth = new();

    private void GrantGlobalAdmin(bool granted)
        => _auth.Setup(a => a.HasGlobalPermissionAsync(It.IsAny<UserContext>(), ManagementPermission.FullAdmin)).ReturnsAsync(granted);

    private IRenderedComponent<AuditLogTab> Render(BunitContext ctx, bool globalAdmin = true, bool failOnce = false)
    {
        GrantGlobalAdmin(globalAdmin);
        if (failOnce)
            _auth.SetupSequence(a => a.HasGlobalPermissionAsync(It.IsAny<UserContext>(), ManagementPermission.FullAdmin))
                .ThrowsAsync(new InvalidOperationException("database down")).ReturnsAsync(true).ReturnsAsync(true);
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        var config = new ConfigRepository(DbFactory, new MemoryCache(new MemoryCacheOptions()));
        var store = new AuditLogStore(DbFactory);
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(new AssetProvider(env.Object));
        ctx.Services.AddSingleton<IConfigRepository>(config);
        ctx.Services.AddScoped<DateFormatService>();
        ctx.Services.AddSingleton(new AuditLogViewModel(
            store, new AuditLog(store, new DemoModeOptions(), NullLogger<AuditLog>.Instance), new AuditDownloadTicketStore(), AuthStateFor("admin"),
            UserContextFactoryFor(("admin", _actor)).Object, _auth.Object, config, NullLogger<AuditLogViewModel>.Instance));
        return ctx.Render<AuditLogTab>();
    }

    [Fact]
    public async Task ShowsEntries_AndFiltersByActor()
    {
        await new AuditLogStore(DbFactory).SaveAsync(
        [
            new AuditEntry { ActorName = "anna", Action = AuditAction.AuditRetentionChanged, TargetType = AuditTargetType.Setting, TargetName = "first-target", Before = "365", After = "90" },
            new AuditEntry { Action = AuditAction.AuditRetentionChanged, TargetType = AuditTargetType.Setting, TargetName = "second-target" },
        ]);
        using var ctx = new BunitContext();
        var cut = Render(ctx);
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("tbody tr").Count), Timeout);
        Assert.Contains("365", cut.Markup);

        cut.Find("#audit-actor").Change("anna");

        cut.WaitForAssertion(() => Assert.Contains("first-target", Assert.Single(cut.FindAll("tbody tr")).TextContent), Timeout);
    }

    private static AuditEntry FileEntry(int i, AuditAction action = AuditAction.Created, Guid? run = null) => new()
    {
        AtUtc = DateTime.UtcNow.AddSeconds(-i), ActorName = "anna", Action = action, TargetType = AuditTargetType.FileOrFolder,
        TargetId = "docs", TargetName = $"docs/Projekte/f{i}.txt", CorrelationId = run,
    };

    [Fact]
    public async Task Series_ExpandsToItsEntries_AndCollapsesAgain()
    {
        await new AuditLogStore(DbFactory).SaveAsync([.. Enumerable.Range(0, 3).Select(i => FileEntry(i)), FileEntry(9, AuditAction.Deleted)]);
        using var ctx = new BunitContext();
        var cut = Render(ctx);
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("tbody tr").Count), Timeout);
        Assert.Contains("docs/Projekte/", cut.Find("tbody tr").TextContent);
        Assert.DoesNotContain("f1.txt", cut.Markup);
        // Only the series has something to open.
        var toggle = Assert.Single(cut.FindAll("tbody button"));
        Assert.Equal("false", toggle.GetAttribute("aria-expanded"));

        toggle.Click();

        Assert.Equal(5, cut.FindAll("tbody tr").Count);
        Assert.Equal("true", cut.Find("tbody button").GetAttribute("aria-expanded"));
        Assert.Contains("f1.txt", cut.Markup);
        // The rows of the entries fill exactly the columns of the table.
        var columns = cut.FindAll("thead th").Count;
        Assert.All(cut.FindAll("tbody tr"), row => Assert.Equal(columns, row.Children.Sum(cell => int.Parse(cell.GetAttribute("colspan") ?? "1"))));

        cut.Find("tbody button").Click();
        Assert.Equal(2, cut.FindAll("tbody tr").Count);
    }

    // A browser cannot take thousands of rows at once; the rest is in the export.
    [Fact]
    public async Task LongSeries_ShowsItsNewestEntries_AndHowManyAreLeft()
    {
        await new AuditLogStore(DbFactory).SaveAsync([.. Enumerable.Range(0, AuditLogTable.MaxSteps + 25).Select(i => FileEntry(i))]);
        using var ctx = new BunitContext();
        var cut = Render(ctx);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("tbody tr")), Timeout);

        cut.Find("tbody button").Click();

        Assert.Equal(1 + AuditLogTable.MaxSteps + 1, cut.FindAll("tbody tr").Count);
        Assert.Contains("25", cut.FindAll("tbody tr")[^1].TextContent);
    }

    // A run has no channel of its own; without a hint it would look as if the user did it by hand.
    [Fact]
    public async Task SyncRun_IsNamedAsTheChannel()
    {
        await new AuditLogStore(DbFactory).SaveAsync([FileEntry(0, run: Guid.NewGuid())]);
        using var ctx = new BunitContext();
        var cut = Render(ctx);

        cut.WaitForAssertion(() => Assert.Equal(Resources.ResourceManager.GetString("Web_Audit_Target_Sync"), cut.Find("tbody tr").Children[3].TextContent.Trim()), Timeout);
    }

    [Fact]
    public void WithoutEntries_ShowsTheEmptyState()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx);

        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".empty-state")), Timeout);
        Assert.All(cut.FindAll(".audit-export"), button => Assert.True(button.HasAttribute("disabled")));
    }

    [Fact]
    public void RetentionField_IsLocked_UntilTheStoredValueIsLoaded()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, failOnce: true);
        cut.WaitForAssertion(() => Assert.True(cut.Find("#audit-retention").HasAttribute("disabled")), Timeout);

        cut.Find(".audit-actions .btn-icon").Click();

        cut.WaitForAssertion(() => Assert.False(cut.Find("#audit-retention").HasAttribute("disabled")), Timeout);
    }

    [Fact]
    public void WithoutGlobalAdmin_ShowsOnlyTheDenial()
    {
        using var ctx = new BunitContext();
        var cut = Render(ctx, globalAdmin: false);

        cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".error-banner")), Timeout);
        Assert.Empty(cut.FindAll("input, table"));
    }

    [Fact]
    public void DeepLink_IsRecognized()
    {
        Assert.True(Settings.TryParseTab("auditlog", out var tab));
        Assert.Equal(SettingsTab.AuditLog, tab);
    }

    // Holding a part of the Global admin rights unlocks other settings tabs, but not this one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SearchDestination_IsOfferedToGlobalAdminsOnly(bool globalAdmin)
    {
        GrantGlobalAdmin(globalAdmin);
        _auth.Setup(a => a.GetEffectivePermissionsAtAsync(It.IsAny<UserContext>(), It.IsAny<ScopeType>(), It.IsAny<Guid>()))
            .ReturnsAsync(globalAdmin ? ManagementPermission.FullAdmin : ManagementPermission.SystemAdmin);

        var found = await SearchDestinations.MatchAsync("audit", _auth.Object, _actor);

        Assert.Equal(globalAdmin, found.Any(d => d.Url == "/settings?tab=auditlog"));
    }

    [Theory]
    [InlineData("Resources.resx")]
    [InlineData("Resources.de.resx")]
    public void EveryKey_IsTranslated(string file)
    {
        var project = Directory.GetParent(MailNotificationTests.FindWebRoot())!.FullName;
        var defined = XDocument.Load(Path.Combine(project, "../Kaimo_File_Server.Core/Language", file)).Root!.Elements("data")
            .Where(e => !string.IsNullOrWhiteSpace(e.Element("value")?.Value)).Select(e => (string)e.Attribute("name")!).ToHashSet();
        string[] sources =
        [
            "Components/Pages/Settings/Components/AuditLogTab.razor", "Components/Pages/Settings/Components/AuditLogTable.razor", "Components/ViewModels/Settings/AuditLogViewModel.cs",
            "Components/Pages/Settings/Settings.razor",
        ];
        var used = sources.SelectMany(s => Regex.Matches(File.ReadAllText(Path.Combine(project, s)), "\"(Web_(?:Audit_|Settings_Tab_AuditLog)\\w*)\""))
            .Select(m => m.Groups[1].Value)
            .Concat(Enum.GetNames<AuditAction>().Select(name => $"Web_Audit_Action_{name}"))
            .Concat(Enum.GetNames<AuditTargetType>().Select(name => $"Web_Audit_Target_{name}"))
            .ToHashSet();

        Assert.True(used.Count > 15);
        Assert.Empty(used.Except(defined).Order());
    }
}
