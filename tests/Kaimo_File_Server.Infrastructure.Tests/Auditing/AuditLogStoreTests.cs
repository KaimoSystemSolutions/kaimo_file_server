using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Infrastructure.Auditing;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Auditing;

/// <summary>Filters, paging and age-based deletion of the audit log.</summary>
public sealed class AuditLogStoreTests : DatabaseTestBase
{
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

    private AuditLogStore Store => new(DbFactory);

    private static AuditEntry Entry(string actor = "anna", string target = "Projekte", int minutesAgo = 0) => new()
    {
        AtUtc = Now.AddMinutes(-minutesAgo),
        ActorName = actor,
        Action = AuditAction.AuditRetentionChanged,
        TargetType = AuditTargetType.Setting,
        TargetName = target,
    };

    private async Task<string[]> TargetsAsync(AuditLogQuery query)
        => (await Store.QueryAsync(query, null, 100)).Select(e => e.TargetName).ToArray();

    [Fact]
    public async Task Query_ReturnsNewestFirst_WithAllFields()
    {
        var actor = Guid.NewGuid();
        var run = Guid.NewGuid();
        var newest = Entry(target: "new");
        (newest.ActorUserId, newest.Channel, newest.TargetId, newest.Before, newest.After, newest.CorrelationId) =
            (actor, Core.Security.SecurityChannel.Web, "key", "1", "2", run);
        await Store.SaveAsync([Entry(target: "old", minutesAgo: 5), newest]);

        var entries = await Store.QueryAsync(new AuditLogQuery(), null, 100);

        Assert.Equal(["new", "old"], entries.Select(e => e.TargetName));
        Assert.Equal((actor, Core.Security.SecurityChannel.Web, "key", "1", "2", run),
            (entries[0].ActorUserId!.Value, entries[0].Channel!.Value, entries[0].TargetId, entries[0].Before, entries[0].After, entries[0].CorrelationId!.Value));
        Assert.Null(entries[1].Channel);
    }

    [Fact]
    public async Task Query_FiltersByActorTargetActionAndPeriod()
    {
        await Store.SaveAsync(
        [
            Entry("Anna", "Projekte"), Entry("bert", "Projekte/alt"), Entry("anna", "Archiv"),
            Entry("anna", "Projekte/früher", minutesAgo: 60),
        ]);

        // Actor and target match a part of the name, in any case.
        Assert.Equal(["Archiv", "Projekte", "Projekte/früher"], (await TargetsAsync(new(Actor: "ANN"))).Order());
        Assert.Equal(["Projekte"], await TargetsAsync(new(Actor: "anna", Target: "projekte", FromUtc: Now.AddMinutes(-1))));
        Assert.Equal(["Projekte/früher"], await TargetsAsync(new(ToUtc: Now)));
        Assert.Equal(4, (await TargetsAsync(new(Action: AuditAction.AuditRetentionChanged))).Length);
        Assert.Empty(await TargetsAsync(new(Action: (AuditAction)999)));
        Assert.Equal(4, (await TargetsAsync(new(TargetType: AuditTargetType.Setting))).Length);
        Assert.Empty(await TargetsAsync(new(TargetType: AuditTargetType.User)));
    }

    [Fact]
    public async Task Query_TreatsWildcardsLiterally()
    {
        await Store.SaveAsync([Entry(target: "100%"), Entry(target: "a_b"), Entry(target: "axb")]);

        Assert.Equal(["100%"], await TargetsAsync(new(Target: "%")));
        Assert.Equal(["a_b"], await TargetsAsync(new(Target: "a_b")));
    }

    // Entries of one batch easily share a timestamp; none may be skipped or repeated at a page break.
    [Fact]
    public async Task Paging_ReturnsEveryEntryOnce_AlsoWithEqualTimestamps()
    {
        await Store.SaveAsync(Enumerable.Range(0, 25).Select(i => Entry(target: $"t{i}", minutesAgo: i / 10)).ToList());

        var seen = new List<long>();
        AuditCursor? cursor = null;
        while (await Store.QueryAsync(new AuditLogQuery(), cursor, 4) is { Count: > 0 } page)
        {
            seen.AddRange(page.Select(e => e.Id));
            cursor = AuditCursor.After(page[^1]);
        }

        Assert.Equal(25, seen.Count);
        Assert.Equal(25, seen.Distinct().Count());
    }

    [Fact]
    public async Task DeleteBefore_RemovesTheOldestFirst_UpToTheBatchSize()
    {
        await Store.SaveAsync([Entry(target: "kept"), Entry(target: "old", minutesAgo: 10), Entry(target: "older", minutesAgo: 20)]);

        Assert.Equal(1, await Store.DeleteBeforeAsync(Now.AddMinutes(-5), 1));
        Assert.Equal(["kept", "old"], await TargetsAsync(new()));
        Assert.Equal(1, await Store.DeleteBeforeAsync(Now.AddMinutes(-5), 10));
        Assert.Equal(["kept"], await TargetsAsync(new()));
    }
}
