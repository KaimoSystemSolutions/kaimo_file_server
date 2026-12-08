using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.ExternalStorage.CloudSync;

/// <summary>
/// <see cref="ICloudSyncJobRunner.EnqueueFollowUp"/>: a run requested while the same sync is
/// already running (e.g. "Run full check") must not be swallowed by the dedupe, because the
/// running job started before the request. It runs once right after the current one.
/// </summary>
public sealed partial class CloudSyncJobRunnerTests
{
    [Fact]
    public async Task FollowUp_WhileTheSameSyncRuns_RunsAgainAfterIt()
    {
        var (runner, execution, provider) = Build();
        var started = Tcs();
        var release = Tcs();
        SetupGatedRun(execution, "projects", started, release);
        await runner.StartAsync(CancellationToken.None);
        Guid running = runner.Enqueue(ShareId, "projects", UserId, "Cloud sync", "detail");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Guid followUp = runner.EnqueueFollowUp(ShareId, "projects", UserId, "Full check", "detail");
        Assert.Equal(running, followUp);
        Assert.Single(runner.Jobs);

        // A second request while one is pending does not add another run.
        runner.EnqueueFollowUp(ShareId, "projects/", UserId, "Full check", "detail");

        release.SetResult();
        await WaitAsync(() => RunCount(execution, "projects") == 2 && runner.Jobs.Count == 0);
        await Task.Delay(100);
        Assert.Equal(2, RunCount(execution, "projects"));
        await StopAsync(runner, provider);
    }

    [Fact]
    public async Task FollowUp_WithoutARunningJob_QueuesASingleRun()
    {
        var (runner, execution, provider) = Build();
        await runner.StartAsync(CancellationToken.None);

        runner.EnqueueFollowUp(ShareId, "projects", UserId, "Full check", "detail");

        await WaitAsync(() => RunCount(execution, "projects") == 1 && runner.Jobs.Count == 0);
        await Task.Delay(100);
        Assert.Equal(1, RunCount(execution, "projects"));
        await StopAsync(runner, provider);
    }

    [Fact]
    public async Task FollowUp_ForAJobStillWaitingInTheQueue_ReusesIt()
    {
        // The queued job has not read its manifest yet, so it already sees the request.
        var (runner, execution, provider) = Build();
        var started = Tcs();
        var release = Tcs();
        SetupGatedRun(execution, "blocker", started, release);
        await runner.StartAsync(CancellationToken.None);
        runner.Enqueue(ShareId, "blocker", UserId, "Cloud sync", "detail");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Guid queued = runner.Enqueue(ShareId, "projects", UserId, "Cloud sync", "detail");

        Assert.Equal(queued, runner.EnqueueFollowUp(ShareId, "projects", UserId, "Full check", "detail"));

        release.SetResult();
        await WaitAsync(() => RunCount(execution, "projects") == 1 && runner.Jobs.Count == 0);
        await Task.Delay(100);
        Assert.Equal(1, RunCount(execution, "projects"));
        await StopAsync(runner, provider);
    }

    [Fact]
    public async Task FollowUp_OfACancelledJob_DoesNotRun()
    {
        var (runner, execution, provider) = Build();
        var started = Tcs();
        execution
            .Setup(service => service.RunAsync(
                ShareId, "projects", It.IsAny<UserContext>(),
                It.IsAny<Action<string?, int>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, string _, UserContext _,
                Action<string?, int>? _, CancellationToken token) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return CloudSyncExecutionResult.Completed;
            });
        await runner.StartAsync(CancellationToken.None);
        Guid running = runner.Enqueue(ShareId, "projects", UserId, "Cloud sync", "detail");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        runner.EnqueueFollowUp(ShareId, "projects", UserId, "Full check", "detail");

        Assert.True(runner.Cancel(running));

        await WaitAsync(() => runner.Jobs.Count == 0);
        await Task.Delay(100);
        Assert.Equal(1, RunCount(execution, "projects"));
        Assert.Empty(runner.Jobs);
        await StopAsync(runner, provider);
    }

    private static int RunCount(Mock<ICloudSyncExecutionService> execution, string localPath)
        => execution.Invocations.Count(invocation =>
            invocation.Method.Name == nameof(ICloudSyncExecutionService.RunAsync)
            && Equals(invocation.Arguments[1], localPath));
}
