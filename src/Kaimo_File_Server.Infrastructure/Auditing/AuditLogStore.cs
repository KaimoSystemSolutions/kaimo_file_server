using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kaimo_File_Server.Infrastructure.Auditing;

/// <summary>EF Core access to the append-only <c>audit_entries</c> table. Stateless, safe as singleton.</summary>
public sealed class AuditLogStore(IDbContextFactory<ApplicationDbContext> dbFactory)
{
    /// <summary>What <see cref="QueryGroupsAsync"/> reads at most for one page.</summary>
    public const int MaxEntriesPerPage = 5000;

    // The only actions whose After is a path; elsewhere it holds permissions or values.
    private static readonly AuditAction[] Moves =
    [
        AuditAction.Renamed, AuditAction.Moved, AuditAction.Recycled, AuditAction.RestoredFromRecycleBin,
        AuditAction.ArchiveExtracted, AuditAction.ArchiveExtractedPartly,
    ];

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
    public Task<IReadOnlyList<AuditEntry>> QueryAsync(
        AuditLogQuery query, AuditCursor? cursor, int take, CancellationToken ct = default)
        => QueryAsync(query, query.Action is { } action ? [action] : null, cursor, take, ct);

    /// <param name="actions">Read instead of the action of the query; null = all.</param>
    private async Task<IReadOnlyList<AuditEntry>> QueryAsync(
        AuditLogQuery query, AuditAction[]? actions, AuditCursor? cursor, int take, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entries = db.AuditEntries.AsNoTracking();
        if (query.FromUtc is { } from)
            entries = entries.Where(e => e.AtUtc >= from);
        if (query.ToUtc is { } to)
            entries = entries.Where(e => e.AtUtc < to);
        if (actions is not null)
            entries = entries.Where(e => actions.Contains(e.Action));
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
            entries = entries.Where(e => e.TargetName.ToLower().Contains(target)
                || e.After != null && Moves.Contains(e.Action) && e.After.ToLower().Contains(target));
        }
        // The first condition alone bounds the index range; the second one splits equal timestamps.
        if (cursor is not null)
            entries = entries.Where(e => e.AtUtc <= cursor.AtUtc && (e.AtUtc < cursor.AtUtc || e.Id < cursor.Id));

        return await entries.OrderByDescending(e => e.AtUtc).ThenByDescending(e => e.Id).Take(take).ToListAsync(ct);
    }

    /// <summary>
    /// The next <paramref name="take"/> rows of the grouped list. A page does not cut through a
    /// save, but a series that is still running where the page ends continues on the next one.
    /// </summary>
    public async Task<AuditGroupPage> QueryGroupsAsync(
        AuditLogQuery query, AuditCursor? cursor, int take, CancellationToken ct = default)
    {
        AuditGroupPage page;
        do
        {
            // What lies before the next possible row need not be read: with a rare action that can be the whole log.
            if (query.Action is { } action)
            {
                var next = await QueryAsync(query, AuditGrouping.EntriesOfEvery(action), cursor, 1, ct);
                if (next.Count == 0)
                    return new AuditGroupPage([], null);
                // The newer steps of the same save count as well.
                var start = next[0].AtUtc + AuditGrouping.SaveWindow;
                if (cursor is null || start < cursor.AtUtc)
                    cursor = new AuditCursor(start, long.MaxValue);
            }
            page = await ReadGroupsAsync(query, cursor, take, ct);
            cursor = page.Next;
        }
        while (page.Groups.Count == 0 && cursor is not null);
        return page;
    }

    // ponytail: a page reads up to MaxEntriesPerPage entries, so a longer series is split over
    // several pages; storing the group with each entry would lift that, at a cost for every write.
    private async Task<AuditGroupPage> ReadGroupsAsync(AuditLogQuery query, AuditCursor? cursor, int take, CancellationToken ct)
    {
        // A save is only recognized when all its steps are read, whichever action is asked for.
        AuditAction[]? read = query.Action is not { } action ? null
            : AuditGrouping.SaveSteps.Contains(action) ? AuditGrouping.SaveSteps : [action];
        var entries = new List<AuditEntry>();
        for (var chunk = take * 4; ; chunk *= 4)
        {
            var size = Math.Min(chunk, MaxEntriesPerPage - entries.Count);
            var found = await QueryAsync(query, read, entries.Count == 0 ? cursor : AuditCursor.After(entries[^1]), size, ct);
            entries.AddRange(found);
            var atEnd = found.Count < size;
            var isFull = entries.Count >= MaxEntriesPerPage;

            var groups = GroupsOf(entries);
            if (groups.Count > take)
            {
                var cut = entries.IndexOf(groups[take].Newest);
                // The older steps of a save on this page may still be missing.
                if (!atEnd && !isFull && entries[cut - 1].AtUtc - entries[^1].AtUtc <= AuditGrouping.SaveWindow)
                    continue;
                cut = AuditGrouping.CutBefore(entries, cut);
                return new AuditGroupPage(GroupsOf(entries[..cut]), AuditCursor.After(entries[cut - 1]));
            }
            if (atEnd)
                return new AuditGroupPage(groups, null);
            if (isFull)
            {
                var next = AuditCursor.After(entries[^1]);
                return new AuditGroupPage(groups, (await QueryAsync(query, read, next, 1, ct)).Count > 0 ? next : null);
            }
        }

        // Read through one of its steps, a save is still a change and not that step.
        List<AuditGroup> GroupsOf(List<AuditEntry> from)
            => AuditGrouping.Group(from).Where(g => query.Action is null || g.Action == query.Action).ToList();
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
