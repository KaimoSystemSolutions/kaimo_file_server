using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Infrastructure.Auditing;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Auditing;

/// <summary>The audit queries on the production database: case folding, paging and values Sqlite would accept anyway.</summary>
public sealed class PostgresAuditLogTests : PostgresTestBase
{
    [PostgresFact]
    public async Task SaveQueryPageAndDelete_WorkOnPostgres()
    {
        var now = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
        var store = new AuditLogStore(DbFactory);
        await store.SaveAsync(Enumerable.Range(0, 7).Select(i => new AuditEntry
        {
            AtUtc = now.AddDays(-i / 2), ActorName = "JÖRG", Channel = SecurityChannel.Web,
            Action = AuditAction.AuditRetentionChanged, TargetType = AuditTargetType.Setting,
            TargetName = $"50%\0\uD83D {i}",
        }).ToList());

        var query = new AuditLogQuery(FromUtc: now.AddDays(-10), Actor: "jörg", Target: "50%");
        var first = await store.QueryAsync(query, null, 4);
        var second = await store.QueryAsync(query, AuditCursor.After(first[^1]), 4);

        Assert.Equal((4, 3), (first.Count, second.Count));
        Assert.Equal(7, first.Concat(second).Select(e => e.Id).Distinct().Count());
        Assert.Equal(1, await store.DeleteBeforeAsync(now.AddDays(-1), 1));
        Assert.Equal(2, await store.DeleteBeforeAsync(now.AddDays(-1), 100));
    }

    [PostgresFact]
    public async Task GroupedQuery_WithActionAndNewPlace_WorksOnPostgres()
    {
        var now = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
        var store = new AuditLogStore(DbFactory);
        AuditEntry Entry(AuditAction action, string target, int second, string? after = null) => new()
        {
            AtUtc = now.AddSeconds(second), ActorName = "anna", Action = action, TargetType = AuditTargetType.FileOrFolder,
            TargetId = "docs", TargetName = target, After = after,
        };
        await store.SaveAsync(
        [
            Entry(AuditAction.Renamed, "docs/Größe.docx", 0, "docs/~WRL1.tmp"), Entry(AuditAction.Renamed, "docs/~WRD0.tmp", 1, "docs/Größe.docx"),
            Entry(AuditAction.Deleted, "docs/~WRL1.tmp", 2), Entry(AuditAction.Moved, "docs/a.txt", 3, "docs/GRÖSSE/a.txt"),
        ]);

        var changed = await store.QueryGroupsAsync(new AuditLogQuery(Action: AuditAction.Changed), null, 10);
        var found = await store.QueryGroupsAsync(new AuditLogQuery(Target: "größe"), null, 10);

        Assert.Equal(("docs/Größe.docx", AuditAction.Changed), (Assert.Single(changed.Groups).TargetName, changed.Groups[0].Action));
        Assert.Equal(["docs/Größe.docx"], found.Groups.Select(g => g.TargetName));
        Assert.Equal(["docs/a.txt"], (await store.QueryGroupsAsync(new AuditLogQuery(Target: "grösse/"), null, 10)).Groups.Select(g => g.TargetName));
    }
}
