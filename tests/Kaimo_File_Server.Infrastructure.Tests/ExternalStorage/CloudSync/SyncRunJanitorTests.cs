using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;
using Kaimo_File_Server.Infrastructure.Repositories.ExternalStorage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.ExternalStorage.CloudSync;

/// <summary>Sync history retention: details after N days, runs after M days, in batches.</summary>
public sealed class SyncRunJanitorTests : DatabaseTestBase
{
    private static readonly DateTime Now = new(2026, 12, 7, 3, 0, 0, DateTimeKind.Utc);
    private readonly Guid _definitionId = Guid.NewGuid();
    private readonly ConfigRepository _config;

    public SyncRunJanitorTests() => _config = new ConfigRepository(DbFactory, new MemoryCache(new MemoryCacheOptions()));

    private SyncRunRepository Runs() => new(DbFactory);

    private SyncRunJanitor Janitor(int batchSize = 1000) => new(
        Runs(), _config, new FixedTime(Now), NullLogger<SyncRunJanitor>.Instance, batchSize);

    private async Task<SyncRun> SeedRunAsync(int daysAgo, int items)
    {
        var run = new SyncRun { SyncDefinitionId = _definitionId, StartedAtUtc = Now.AddDays(-daysAgo) };
        await Runs().InsertRunAsync(run);
        await Runs().InsertItemsAsync(Enumerable.Range(0, items).Select(i => new SyncRunItem
        {
            RunId = run.Id, SyncDefinitionId = _definitionId, Path = $"p/{i}", Action = SyncRunAction.Created
        }).ToList());
        return run;
    }

    [Fact]
    public async Task Defaults_DropDetailsAfter90Days_AndRunsAfter365Days_InBatches()
    {
        var fresh = await SeedRunAsync(daysAgo: 10, items: 2);
        var oldDetails = await SeedRunAsync(daysAgo: 100, items: 7);
        var expired = await SeedRunAsync(daysAgo: 400, items: 3);

        await Janitor(batchSize: 2).RunOnceAsync(CancellationToken.None);

        Assert.Equal(2, (await Runs().GetItemsAsync(fresh.Id)).Count);
        Assert.Empty(await Runs().GetItemsAsync(oldDetails.Id));
        Assert.NotNull(await Runs().GetRunAsync(oldDetails.Id));
        Assert.Null(await Runs().GetRunAsync(expired.Id));
    }

    [Fact]
    public async Task ConfiguredDays_AreUsed_AndZeroKeepsForever()
    {
        await _config.SetAsync(SyncRunJanitor.ItemRetentionDaysConfigKey, 5);
        await _config.SetAsync(SyncRunJanitor.RunRetentionDaysConfigKey, 0);
        var recent = await SeedRunAsync(daysAgo: 6, items: 1);
        var ancient = await SeedRunAsync(daysAgo: 4000, items: 1);

        await Janitor().RunOnceAsync(CancellationToken.None);

        Assert.Empty(await Runs().GetItemsAsync(recent.Id));
        Assert.NotNull(await Runs().GetRunAsync(ancient.Id));
    }

    [Fact]
    public async Task HugeRetention_IsCapped_InsteadOfBreakingTheCleanup()
    {
        await _config.SetAsync(SyncRunJanitor.ItemRetentionDaysConfigKey, int.MaxValue);
        await _config.SetAsync(SyncRunJanitor.RunRetentionDaysConfigKey, int.MaxValue);
        var run = await SeedRunAsync(daysAgo: 10, items: 1);

        await Janitor().RunOnceAsync(CancellationToken.None);

        Assert.Single(await Runs().GetItemsAsync(run.Id));
    }

    [Fact]
    public async Task RunsStillRunningPastTheLeaseCap_AreMarkedInterrupted()
    {
        var current = new SyncRun { SyncDefinitionId = _definitionId, StartedAtUtc = Now.AddHours(-1), Status = SyncRunStatus.Running };
        var crashed = new SyncRun { SyncDefinitionId = _definitionId, StartedAtUtc = Now.AddHours(-8), Status = SyncRunStatus.Running };
        var finished = new SyncRun { SyncDefinitionId = _definitionId, StartedAtUtc = Now.AddHours(-9), Status = SyncRunStatus.Succeeded };
        foreach (var run in new[] { current, crashed, finished })
            await Runs().InsertRunAsync(run);

        await Janitor().RunOnceAsync(CancellationToken.None);

        Assert.Equal(SyncRunStatus.Running, (await Runs().GetRunAsync(current.Id))!.Status);
        Assert.Equal(SyncRunStatus.Interrupted, (await Runs().GetRunAsync(crashed.Id))!.Status);
        Assert.Null((await Runs().GetRunAsync(crashed.Id))!.FinishedAtUtc);
        Assert.Equal(SyncRunStatus.Succeeded, (await Runs().GetRunAsync(finished.Id))!.Status);
    }

    private sealed class FixedTime(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
