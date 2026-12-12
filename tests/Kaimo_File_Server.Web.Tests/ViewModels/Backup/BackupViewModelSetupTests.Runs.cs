using Bunit;
using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.Backup.Restic;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Components.Pages.Backup.Components;
using Kaimo_File_Server.Web.Components.ViewModels.Backup;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Web.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Backup;

/// <summary>Keeping runs current while the runner works, and opening a run through a link.</summary>
public sealed partial class BackupViewModelSetupTests
{
    private async Task<BackupRun> SeedRunAsync()
    {
        _auth.Setup(a => a.GetAuthorizedShareIdsAsync(It.IsAny<UserContext>(), It.IsAny<ManagementPermission>()))
            .ReturnsAsync(AuthorizedScopeResult.Unrestricted());
        await using var db = NewContext();
        var repo = new BackupRepository { Name = "NAS", State = BackupRepositoryState.Active };
        var run = new BackupRun { RepositoryId = repo.Id, Type = BackupRunType.Backup };
        db.BackupRepositories.Add(repo);
        db.BackupRuns.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    private static BackupRunSnapshot Active(Guid runId, bool isRunning)
        => new(runId, Guid.Empty, "Nightly", null, 0, DateTimeOffset.UtcNow, isRunning, false);

    private void DatabaseDown()
        => _auth.Setup(a => a.GetAuthorizedShareIdsAsync(It.IsAny<UserContext>(), It.IsAny<ManagementPermission>()))
            .ThrowsAsync(new InvalidOperationException("database down"));

    [Fact]
    public async Task LinkedRun_DatabaseFailure_IsReportedInsteadOfThrown()
    {
        var vm = await NewFormAsync(connectExisting: true);
        DatabaseDown();

        await vm.LinkRunAsync(Guid.NewGuid());

        Assert.Equal(BackupViewModel.R("Web_Settings_LoadFailed"), vm.ErrorMessage);
    }

    [Fact]
    public async Task ReloadAfterARun_ThatFailed_IsRepeatedOnTheNextRunnerEvent()
    {
        var run = await SeedRunAsync();
        _activeRuns = [Active(run.Id, isRunning: true)];
        var vm = await NewFormAsync(connectExisting: true);
        await using (var db = NewContext())
        {
            db.BackupRuns.Single().Status = BackupRunStatus.Succeeded;
            await db.SaveChangesAsync();
        }
        _activeRuns = [];

        DatabaseDown();
        await vm.ReloadIfRunsChangedAsync();
        Assert.Equal(BackupRunStatus.Queued, Assert.Single(vm.Runs).Status);

        _auth.Setup(a => a.GetAuthorizedShareIdsAsync(It.IsAny<UserContext>(), It.IsAny<ManagementPermission>()))
            .ReturnsAsync(AuthorizedScopeResult.Unrestricted());
        await vm.ReloadIfRunsChangedAsync();
        Assert.Equal(BackupRunStatus.Succeeded, Assert.Single(vm.Runs).Status);
    }

    [Fact]
    public async Task StatusOf_FollowsTheRunner_UntilTheRunHasAFinalStatus()
    {
        var run = await SeedRunAsync();
        var vm = await NewFormAsync(connectExisting: true);
        Assert.Equal(BackupRunStatus.Queued, vm.StatusOf(run));

        _activeRuns = [Active(run.Id, isRunning: true)];
        Assert.Equal(BackupRunStatus.Running, vm.StatusOf(run));

        run.Status = BackupRunStatus.Failed;
        Assert.Equal(BackupRunStatus.Failed, vm.StatusOf(run));
    }

    [Fact]
    public async Task Activity_FocusesALinkedRun_ButNotWhenTheLinkGoesAway()
    {
        var run = await SeedRunAsync();
        var vm = await NewFormAsync(connectExisting: true);
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var env = new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>();
        env.SetupGet(e => e.WebRootPath).Returns(MailNotificationTests.FindWebRoot());
        ctx.Services.AddSingleton(new AssetProvider(env.Object));
        ctx.Services.AddSingleton(new DateFormatService(Mock.Of<IConfigRepository>()));
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddSingleton(vm);
        int Focused() => ctx.JSInterop.Invocations.Count(i => i.Identifier.EndsWith("focus", StringComparison.Ordinal));

        var cut = ctx.Render<BackupActivity>(p => p.Add(a => a.LinkedRunId, run.Id));
        Assert.Equal(1, Focused());

        cut.Render(p => p.Add(a => a.LinkedRunId, (Guid?)null));

        Assert.Equal(1, Focused());
        Assert.Single(cut.FindAll(".workspace-row--selected")); // the selection itself stays
    }
}
