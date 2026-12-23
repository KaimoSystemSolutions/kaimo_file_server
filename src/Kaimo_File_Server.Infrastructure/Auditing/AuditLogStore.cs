using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kaimo_File_Server.Infrastructure.Auditing;

/// <summary>EF Core access to the append-only <c>audit_entries</c> table. Stateless, safe as singleton.</summary>
public sealed class AuditLogStore(IDbContextFactory<ApplicationDbContext> dbFactory)
{
    /// <summary>
    /// Inserts a batch. If a COMMIT succeeds but its acknowledgement is lost, the retry stores the
    /// batch a second time; a duplicated line is accepted, a missing one would not be.
    /// </summary>
    public async Task SaveAsync(IReadOnlyCollection<AuditEntry> entries, CancellationToken ct = default)
    {
        // An entry whose earlier attempt failed must draw a fresh identity value.
        foreach (var entry in entries)
            entry.Id = 0;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.AuditEntries.AddRange(entries);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The newest <paramref name="take"/> matching entries behind <paramref name="cursor"/> (null = from the top).</summary>
    // ponytail: name filters read the whole period (no index can match a part of a name without
    // pg_trgm); add a trigram index if searching years of file events gets slow.
    public async Task<IReadOnlyList<AuditEntry>> QueryAsync(
        AuditLogQuery query, AuditCursor? cursor, int take, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entries = db.AuditEntries.AsNoTracking();
        if (query.FromUtc is { } from)
            entries = entries.Where(e => e.AtUtc >= from);
        if (query.ToUtc is { } to)
            entries = entries.Where(e => e.AtUtc < to);
        if (query.Action is { } action)
            entries = entries.Where(e => e.Action == action);
        if (query.TargetType is { } targetType)
            entries = entries.Where(e => e.TargetType == targetType);
        if (!string.IsNullOrWhiteSpace(query.Actor))
        {
            var actor = query.Actor.Trim().ToLowerInvariant();
            entries = entries.Where(e => e.ActorName != null && e.ActorName.ToLower().Contains(actor));
        }
        if (!string.IsNullOrWhiteSpace(query.Target))
        {
            var target = query.Target.Trim().ToLowerInvariant();
            entries = entries.Where(e => e.TargetName.ToLower().Contains(target));
        }
        // The first condition alone bounds the index range; the second one splits equal timestamps.
        if (cursor is not null)
            entries = entries.Where(e => e.AtUtc <= cursor.AtUtc && (e.AtUtc < cursor.AtUtc || e.Id < cursor.Id));

        return await entries.OrderByDescending(e => e.AtUtc).ThenByDescending(e => e.Id).Take(take).ToListAsync(ct);
    }

    /// <summary>Deletes up to <paramref name="batchSize"/> of the oldest entries before the cutoff.</summary>
    public async Task<int> DeleteBeforeAsync(DateTime cutoffUtc, int batchSize, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.AuditEntries
            .Where(e => e.AtUtc < cutoffUtc)
            .OrderBy(e => e.AtUtc)
            .Take(batchSize)
            .ExecuteDeleteAsync(ct);
    }
}
