using Bunit;
using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Infrastructure.Backup.Restic;
using Kaimo_File_Server.Web.Components.Pages.Backup.Components;
using Kaimo_File_Server.Web.Components.ViewModels.Backup;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Pages;

/// <summary>A day bar of the backup overview: its segments, and the popover listing the day's runs.</summary>
public class BackupDayBarTests
{
    private static readonly DateOnly Date = new(2026, 12, 11);

    private static BackupRunSummary Run(int hour, BackupRunStatus status = BackupRunStatus.Succeeded, string? error = null, int warnings = 0)
    {
        var start = Date.ToDateTime(new TimeOnly(hour, 0), DateTimeKind.Utc);
        return new(Guid.NewGuid(), Guid.NewGuid(), status, BackupRunTrigger.Scheduled, start, start, start.AddSeconds(252), 2048, warnings, error);
    }

    private static BunitContext NewContext()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        ctx.Services.AddSingleton(new AssetProvider(env.Object));
        ctx.Services.AddSingleton(new DateFormatService(Mock.Of<IConfigRepository>()));
        return ctx;
    }

    private static IRenderedComponent<BackupDayBar> Render(BunitContext ctx, BackupDay day, Action<Guid>? onOpen = null)
        => ctx.Render<BackupDayBar>(p => p.Add(b => b.JobName, "Nightly").Add(b => b.Day, day)
            .Add(b => b.OnOpenRun, (Guid id) => onOpen?.Invoke(id)));

    private static BackupDay Ran(params BackupRunSummary[] runs) => new(Date, BackupDayState.Ran, runs, null);

    [Fact]
    public void Segments_AreSizedByTheirRuns_AndNamedForScreenReaders()
    {
        using var ctx = NewContext();
        var cut = Render(ctx, Ran(Run(1), Run(2), Run(3, BackupRunStatus.Failed, "unreachable")));

        Assert.Equal(2, cut.FindAll(".backup-day-segment").Count);
        Assert.Contains("flex-grow: 2", cut.Find(".backup-day-segment--succeeded").GetAttribute("style"));
        Assert.Contains("flex-grow: 1", cut.Find(".backup-day-segment--failed").GetAttribute("style"));
        var label = cut.Find(".backup-day-bar").GetAttribute("aria-label")!;
        Assert.Contains("Nightly", label);
        Assert.Contains("1 × " + BackupUi.RunStatusLabel(BackupRunStatus.Failed), label);
        Assert.Contains("2 × " + BackupUi.RunStatusLabel(BackupRunStatus.Succeeded), label);
    }

    [Fact]
    public void Click_OpensThePopover_WithEveryRun_AndEscapeClosesIt()
    {
        using var ctx = NewContext();
        var cut = Render(ctx, Ran([.. Enumerable.Range(0, 24).Select(h => Run(h))]));
        Assert.Empty(cut.FindAll(".backup-day-popover"));

        cut.Find(".backup-day-bar").Click();

        Assert.Equal(24, cut.FindAll(".backup-day-run").Count);
        Assert.Equal("true", cut.Find(".backup-day-bar").GetAttribute("aria-expanded"));
        Assert.Contains("4 min 12 s", cut.Find(".backup-day-run").TextContent);
        Assert.Contains(BackupUi.TriggerLabel(BackupRunTrigger.Scheduled), cut.Find(".backup-day-run").TextContent);

        cut.Find(".backup-day").KeyDown(new KeyboardEventArgs { Key = "Escape" });
        Assert.Empty(cut.FindAll(".backup-day-popover"));
    }

    [Fact]
    public void Hover_OpensAndLeavingCloses()
    {
        using var ctx = NewContext();
        var cut = Render(ctx, Ran(Run(1)));

        cut.Find(".backup-day").MouseEnter();
        cut.WaitForElement(".backup-day-popover");

        cut.Find(".backup-day").MouseLeave();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".backup-day-popover")));
    }

    [Fact]
    public void ClickingATime_OpensThatRun()
    {
        using var ctx = NewContext();
        var second = Run(5);
        Guid? opened = null;
        var cut = Render(ctx, Ran(Run(1), second), id => opened = id);

        cut.Find(".backup-day-bar").Click();
        cut.FindAll(".backup-day-run-open")[1].Click();

        Assert.Equal(second.Id, opened);
    }

    [Fact]
    public void ErrorText_HangsOnTheStatus_OnlyForProblems()
    {
        using var ctx = NewContext();
        var cut = Render(ctx, Ran(Run(1), Run(2, BackupRunStatus.Failed, "interrupted"), Run(3, BackupRunStatus.SucceededWithWarnings, warnings: 7)));

        cut.Find(".backup-day-bar").Click();

        var tips = cut.FindAll("[role=tooltip]");
        Assert.Equal(2, tips.Count);
        Assert.Contains(BackupViewModel.ErrorText("interrupted"), tips[0].TextContent);
        Assert.Contains("7", tips[1].TextContent);
    }

    /// <summary>Facts stand in aligned columns and swatch chips, never chained with middle dots (DESIGN_SPEC §10.5).</summary>
    [Fact]
    public void Popover_ShowsFactsAsColumnsAndChips_WithoutSeparatorDots()
    {
        using var ctx = NewContext();
        var running = Run(5, BackupRunStatus.Running) with { FinishedAtUtc = null, BytesAdded = 0 };
        var cut = Render(ctx, Ran(Run(1), Run(2, BackupRunStatus.Failed, "unreachable"), running));

        cut.Find(".backup-day-bar").Click();

        Assert.DoesNotContain("·", cut.Markup);
        Assert.Equal(3, cut.FindAll(".backup-day-outcomes > li").Count);
        // An unknown duration or size keeps its (empty) column, so the rows stay aligned.
        Assert.All(cut.FindAll(".backup-day-run-open"), row => Assert.Equal(4, row.Children.Length));
        Assert.Equal("", cut.FindAll(".backup-day-run-open")[2].Children[1].TextContent.Trim());
    }

    [Theory]
    [InlineData(BackupDayState.Missed, "Web_Backup_Day_MissedAt")]
    [InlineData(BackupDayState.Upcoming, "Web_Backup_Day_PlannedAt")]
    public void DayWithoutRuns_NamesTheSlot(BackupDayState state, string key)
    {
        using var ctx = NewContext();
        var cut = Render(ctx, new BackupDay(Date, state, [], Date.ToDateTime(new TimeOnly(2, 0), DateTimeKind.Utc)));

        cut.Find(".backup-day-bar").Click();

        Assert.Contains(string.Format(BackupViewModel.R(key), "02:00"), cut.Find(".backup-day-popover").TextContent);
        Assert.Equal(state == BackupDayState.Missed, cut.FindAll(".backup-day-bar--missed").Count == 1);
    }
}
