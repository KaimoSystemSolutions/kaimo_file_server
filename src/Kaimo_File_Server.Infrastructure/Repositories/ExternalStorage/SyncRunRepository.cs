using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;
using Kaimo_File_Server.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kaimo_File_Server.Infrastructure.Repositories.ExternalStorage;

/// <summary>EF Core persistence of the sync change history.</summary>
public sealed class SyncRunRepository(IDbContextFactory<ApplicationDbContext> dbFactory) : ISyncRunRepository
{
    public async Task InsertRunAsync(SyncRun run, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        db.SyncRuns.Add(run);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task InsertItemsAsync(IReadOnlyList<SyncRunItem> items, CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
            return;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        db.SyncRunItems.AddRange(items);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task ReplaceItemsAsync(
        IReadOnlyCollection<long> removeIds,
        IReadOnlyList<SyncRunItem> add,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        db.SyncRunItems.RemoveRange(removeIds.Select(id => new SyncRunItem { Id = id }));
        db.SyncRunItems.AddRange(add);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task CompleteRunAsync(SyncRun run, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        bool exists = await db.SyncRuns.AnyAsync(r => r.Id == run.Id, cancellationToken);
        if (exists)
            db.SyncRuns.Update(run);
        else
            db.SyncRuns.Add(run);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<SyncRun>> ListRunsAsync(
        Guid syncDefinitionId, int take, bool onlyWithChanges = false, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.SyncRuns.AsNoTracking()
            .Where(r => r.SyncDefinitionId == syncDefinitionId)
            .Where(r => !onlyWithChanges || r.Kind != SyncRunKind.Run
                        || r.Status != SyncRunStatus.Succeeded || !r.HasItemDetails || r.FailureCount > 0
                        // SyncRun.TotalChanges, spelled out for the translation to SQL.
                        || r.CreatedToLocal + r.CreatedToRemote + r.ChangedToLocal + r.ChangedToRemote
                        + r.DeletedLocal + r.DeletedRemote + r.MovedGuessed > 0)
            .OrderByDescending(r => r.StartedAtUtc)
            .Take(take)
            .ToListAsync(cancellationToken);
    }

    public async Task<SyncRun?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.SyncRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId, cancellationToken);
    }

    public async Task<IReadOnlyList<SyncRunItem>> GetItemsAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.SyncRunItems.AsNoTracking()
            .Where(i => i.RunId == runId)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<SyncPathHistoryEntry>> GetPathHistoryAsync(
        Guid syncDefinitionId, string path, int take, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await (
                from item in db.SyncRunItems.AsNoTracking()
                join run in db.SyncRuns.AsNoTracking() on item.RunId equals run.Id
                where item.SyncDefinitionId == syncDefinitionId
                      && (item.Path == path || item.OldPath == path)
                orderby run.StartedAtUtc descending
                select new { item, run.StartedAtUtc })
            .Take(take)
            .ToListAsync(cancellationToken);
        return rows.Select(row => new SyncPathHistoryEntry(row.item.RunId, row.StartedAtUtc, row.item)).ToList();
    }

    public async Task<IReadOnlyList<SyncRun>> ListDeletedSyncsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // An imported definition is only disabled on delete (a tombstone the importer respects).
        return await db.SyncRuns.AsNoTracking()
            .Where(r => r.Kind == SyncRunKind.DefinitionDeleted
                        && !db.SyncDefinitions.Any(d => d.Id == r.SyncDefinitionId
                                                        && d.MigrationSource != SyncDefinition.DeletedByFirstClassEditorSource))
            .OrderByDescending(r => r.StartedAtUtc)
            .ToListAsync(cancellationToken);
    }

    public async Task<int> DeleteItemsBeforeAsync(
        DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var ids = await (
                from item in db.SyncRunItems
                join run in db.SyncRuns on item.RunId equals run.Id
                where run.StartedAtUtc < cutoffUtc
                orderby item.Id
                select item.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
        if (ids.Count == 0)
            return 0;
        return await db.SyncRunItems.Where(i => ids.Contains(i.Id)).ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<int> DeleteRunsBeforeAsync(
        DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var ids = await db.SyncRuns
            .Where(r => r.StartedAtUtc < cutoffUtc)
            .OrderBy(r => r.StartedAtUtc)
            .Select(r => r.Id)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
        if (ids.Count == 0)
            return 0;
        // Explicit, not only the cascade: details normally expired long before their run.
        await db.SyncRunItems.Where(i => ids.Contains(i.RunId)).ExecuteDeleteAsync(cancellationToken);
        return await db.SyncRuns.Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<int> MarkStaleRunsInterruptedAsync(
        DateTime startedBeforeUtc, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.SyncRuns
            .Where(r => r.Status == SyncRunStatus.Running && r.StartedAtUtc < startedBeforeUtc)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.Status, SyncRunStatus.Interrupted), cancellationToken);
    }
}
