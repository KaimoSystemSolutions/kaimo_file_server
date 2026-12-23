using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Kaimo_File_Server.Infrastructure.Logging;

/// <summary>
/// Everything a <see cref="LogCorrelation"/> can name, for the object picker of the log viewer.
/// Reads ids and names only, never credentials. Callers check the permission to view system logs.
/// </summary>
public class LogObjectCatalog(IDbContextFactory<ApplicationDbContext> dbFactory)
{
    public virtual async Task<IReadOnlyList<LogObjectRef>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var syncs = await (
                from sync in db.SyncDefinitions.AsNoTracking()
                where sync.MigrationSource != SyncDefinition.DeletedByFirstClassEditorSource
                join share in db.ShareDefinitions.AsNoTracking() on sync.LocalShareId equals share.Id into shares
                from share in shares.DefaultIfEmpty()
                select new { sync.Id, sync.DisplayName, sync.LocalPath, Share = share == null ? "" : share.Name })
            .ToListAsync(cancellationToken);
        var connections = await db.StorageConnections.AsNoTracking()
            .Select(c => new { c.Id, c.Name }).ToListAsync(cancellationToken);
        var jobs = await db.BackupJobs.AsNoTracking()
            .Select(j => new { j.Id, j.Name }).ToListAsync(cancellationToken);
        var repositories = await db.BackupRepositories.AsNoTracking()
            .Select(r => new { r.Id, r.Name }).ToListAsync(cancellationToken);

        return
        [
            .. syncs.Select(s => new LogObjectRef(LogCorrelation.Sync, s.Id,
                FirstText(s.DisplayName, s.LocalPath, s.Share), s.LocalPath.Length == 0 ? s.Share : $"{s.Share}/{s.LocalPath}")),
            .. connections.Select(c => new LogObjectRef(LogCorrelation.Connection, c.Id, c.Name)),
            .. jobs.Select(j => new LogObjectRef(LogCorrelation.BackupJob, j.Id, j.Name)),
            .. repositories.Select(r => new LogObjectRef(LogCorrelation.BackupRepository, r.Id, r.Name)),
        ];
    }

    private static string FirstText(params string[] candidates)
        => candidates.FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) ?? "";
}
