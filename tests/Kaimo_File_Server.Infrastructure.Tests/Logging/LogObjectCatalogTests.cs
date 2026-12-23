using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Infrastructure.Logging;
using Kaimo_File_Server.Tests.Common;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Logging;

/// <summary>The objects the log viewer's picker offers: whatever a log correlation can name.</summary>
public sealed class LogObjectCatalogTests : DatabaseTestBase
{
    [Fact]
    public async Task Lists_syncs_connections_jobs_and_repositories()
    {
        var share = SeedShare("projects");
        var connection = new StorageConnection { ProviderId = "sftp", Name = "NAS" };
        var named = new SyncDefinition { ConnectionId = connection.Id, LocalShareId = share.Id, LocalPath = "a", DisplayName = "Büro" };
        var unnamed = new SyncDefinition { ConnectionId = connection.Id, LocalShareId = share.Id, LocalPath = "b/c" };
        var wholeShare = new SyncDefinition { ConnectionId = connection.Id, LocalShareId = share.Id };
        // Kept only so the importer does not recreate it; users no longer see it anywhere.
        var deleted = new SyncDefinition
        {
            ConnectionId = connection.Id, LocalShareId = share.Id, LocalPath = "old", DisplayName = "Old",
            Enabled = false, MigrationSource = SyncDefinition.DeletedByFirstClassEditorSource
        };
        var repository = new BackupRepository { Name = "B2" };
        var job = new BackupJob { Name = "Nightly", RepositoryId = repository.Id };
        await using (var db = NewContext())
        {
            db.AddRange(connection, repository);
            await db.SaveChangesAsync();
            db.AddRange(named, unnamed, wholeShare, deleted, job);
            await db.SaveChangesAsync();
        }

        var objects = await new LogObjectCatalog(DbFactory).ListAsync();

        Assert.Equal(6, objects.Count);
        Assert.Contains(new LogObjectRef(LogCorrelation.Sync, named.Id, "Büro", "projects/a"), objects);
        // Without a display name the log uses the path, so the picker does as well.
        Assert.Contains(new LogObjectRef(LogCorrelation.Sync, unnamed.Id, "b/c", "projects/b/c"), objects);
        Assert.Contains(new LogObjectRef(LogCorrelation.Sync, wholeShare.Id, "projects", "projects"), objects);
        Assert.Contains(new LogObjectRef(LogCorrelation.Connection, connection.Id, "NAS"), objects);
        Assert.Contains(new LogObjectRef(LogCorrelation.BackupJob, job.Id, "Nightly"), objects);
        Assert.Contains(new LogObjectRef(LogCorrelation.BackupRepository, repository.Id, "B2"), objects);
    }
}
