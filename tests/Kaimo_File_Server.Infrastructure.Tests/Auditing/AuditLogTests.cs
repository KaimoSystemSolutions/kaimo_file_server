using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Security.Demo;
using Kaimo_File_Server.Infrastructure.Auditing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Auditing;

/// <summary>The queue in front of the audit table: recording never fails and nothing is lost on the way.</summary>
public sealed class AuditLogTests : DatabaseTestBase
{
    private readonly FailingSaves _failure = new();

    private AuditLog Create(bool demo = false, int capacity = 10_000) => new(
        new AuditLogStore(FactoryWith(_failure)), new DemoModeOptions { ReadOnly = demo }, NullLogger<AuditLog>.Instance, capacity);

    private static AuditEntry Entry(string target) => new()
    {
        Action = AuditAction.AuditRetentionChanged, TargetType = AuditTargetType.Setting, TargetName = target,
    };

    private async Task<List<string>> StoredAsync()
    {
        await using var db = NewContext();
        return await db.AuditEntries.OrderBy(e => e.Id).Select(e => e.TargetName).ToListAsync();
    }

    [Fact]
    public async Task Flush_StoresEverythingRecorded_InSeveralBatches()
    {
        using var log = Create();
        for (var i = 0; i < AuditLog.BatchSize * 2 + 1; i++)
            log.Record(Entry($"t{i}"));
        Assert.Empty(await StoredAsync());

        await log.FlushAsync();

        Assert.Equal(AuditLog.BatchSize * 2 + 1, (await StoredAsync()).Count);
    }

    // Entries that arrive during a commit wait for the next flush. Otherwise a steady load keeps one
    // flush running for good, with a commit for every few entries.
    [Fact]
    public async Task Flush_EndsWhileEntriesKeepArriving()
    {
        using var log = Create();
        var saves = 0;
        _failure.OnSaving = () =>
        {
            if (++saves <= 5)
                log.Record(Entry($"during {saves}"));
        };
        log.Record(Entry("a"));

        await log.FlushAsync();

        Assert.Equal(1, saves);
        Assert.Equal(["a"], await StoredAsync());
        await log.FlushAsync();
        Assert.Equal(["a", "during 1"], await StoredAsync());
    }

    [Fact]
    public async Task FailedFlush_KeepsTheEntriesForTheNextOne()
    {
        using var log = Create();
        log.Record(Entry("a"));
        log.Record(Entry("b"));
        _failure.Active = true;
        await Assert.ThrowsAnyAsync<Exception>(() => log.FlushAsync());

        _failure.Active = false;
        await log.FlushAsync();

        Assert.Equal(["a", "b"], await StoredAsync());
    }

    [Fact]
    public async Task FullQueue_DropsNewEntries_WithoutFailingTheCaller()
    {
        using var log = Create(capacity: 2);
        foreach (var name in new[] { "a", "b", "c" })
            log.Record(Entry(name));

        await log.FlushAsync();

        Assert.Equal(["a", "b"], await StoredAsync());
    }

    [Fact]
    public async Task Service_StoresInTheBackground_AndDrainsOnStop()
    {
        using var log = Create();
        await log.StartAsync(CancellationToken.None);
        log.Record(Entry("a"));
        for (var i = 0; i < 100 && (await StoredAsync()).Count == 0; i++)
            await Task.Delay(50);
        Assert.Equal(["a"], await StoredAsync());

        log.Record(Entry("b"));
        await log.StopAsync(CancellationToken.None);

        Assert.Equal(["a", "b"], await StoredAsync());
    }

    [Fact]
    public async Task ReadOnlyDemo_RecordsNothing()
    {
        using var log = Create(demo: true);
        log.Record(Entry("a"));

        await log.FlushAsync();

        Assert.Empty(await StoredAsync());
    }

    private sealed class FailingSaves : SaveChangesInterceptor
    {
        public bool Active { get; set; }
        public Action? OnSaving { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            OnSaving?.Invoke();
            return Active ? throw new InvalidOperationException("database down") : ValueTask.FromResult(result);
        }
    }
}
