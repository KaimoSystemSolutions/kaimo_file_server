using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Security.Demo;
using Kaimo_File_Server.Infrastructure.Auditing;
using Kaimo_File_Server.Infrastructure.Configuration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Auditing;

/// <summary>Audit entries disappear only after the configured number of days, at night.</summary>
public sealed class AuditRetentionServiceTests : DatabaseTestBase
{
    private static readonly DateTime Now = new(2026, 12, 23, 3, 0, 0, DateTimeKind.Utc);
    private readonly ConfigRepository _config;

    public AuditRetentionServiceTests() => _config = new ConfigRepository(DbFactory, new MemoryCache(new MemoryCacheOptions()));

    private async Task<string[]> RunAsync(params int[] daysAgo)
    {
        var store = new AuditLogStore(DbFactory);
        await store.SaveAsync(daysAgo.Select(days => new AuditEntry
        {
            AtUtc = Now.AddDays(-days), Action = AuditAction.AuditRetentionChanged, TargetName = $"{days}",
        }).ToList());

        var services = new ServiceCollection().AddSingleton<IConfigRepository>(_config).BuildServiceProvider();
        using var service = new AuditRetentionService(
            store, services.GetRequiredService<IServiceScopeFactory>(), new DemoModeOptions(),
            new MutableTimeProvider { Now = Now }, NullLogger<AuditRetentionService>.Instance, batchSize: 2);
        await service.RunOnceAsync(CancellationToken.None);
        return (await store.QueryAsync(new AuditLogQuery(), null, 100)).Select(e => e.TargetName).ToArray();
    }

    [Fact]
    public async Task Default_KeepsAYear_AndDeletesInBatches()
        => Assert.Equal(["1", "364"], await RunAsync(1, 364, 366, 400, 500, 600, 700));

    [Fact]
    public async Task ConfiguredDays_AreUsed()
    {
        await _config.SetAsync(AuditRetentionService.ConfigKey, 30);
        Assert.Equal(["29"], await RunAsync(29, 31));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task ZeroOrLess_KeepsForever(int days)
    {
        await _config.SetAsync(AuditRetentionService.ConfigKey, days);
        Assert.Equal(["4000"], await RunAsync(4000));
    }

    [Fact]
    public async Task HugeValue_IsCapped()
    {
        await _config.SetAsync(AuditRetentionService.ConfigKey, int.MaxValue);
        Assert.Equal(["4000"], await RunAsync(4000));
    }

    [Theory]
    [InlineData("2026-12-23T00:30:00Z", "2026-12-23T02:00:00Z")] // 01:30 in Berlin: tonight
    [InlineData("2026-12-23T02:00:00Z", "2026-12-24T02:00:00Z")] // exactly 03:00: the next night
    [InlineData("2026-12-23T12:00:00Z", "2026-12-24T02:00:00Z")]
    [InlineData("2026-07-01T12:00:00Z", "2026-07-02T01:00:00Z")] // daylight saving time
    public void NextRun_IsThreeAtNight_InTheServerTimeZone(string now, string expected)
        => Assert.Equal(
            DateTimeOffset.Parse(expected).UtcDateTime,
            AuditRetentionService.NextRunUtc(DateTimeOffset.Parse(now).UtcDateTime, TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin")));
}
