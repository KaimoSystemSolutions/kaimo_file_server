using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Infrastructure.Repositories.ExternalStorage;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Repositories.ExternalStorage;

// Deleting a sync keeps its run history and records who deleted it.
public sealed partial class SyncDefinitionRepositoryTests
{
    private async Task<(SyncDefinition Definition, StorageConnection Connection)> SeedSyncAsync(string? migrationSource = null)
    {
        var share = SeedShare($"history-{Guid.NewGuid():N}");
        var connection = new StorageConnection
        {
            ProviderId = "onedrive", Name = "OneDrive Vertrieb", State = StorageConnectionState.Ready, ConcurrencyVersion = 1
        };
        var definition = new SyncDefinition
        {
            ConnectionId = connection.Id,
            LocalShareId = share.Id,
            LocalPath = "projekte",
            RemotePath = "/Vertrieb",
            DisplayName = "Projekte",
            Mode = SyncMode.Push,
            MigrationSource = migrationSource
        };
        await using var db = NewContext();
        db.StorageConnections.Add(connection);
        db.SyncDefinitions.Add(definition);
        await db.SaveChangesAsync();
        return (definition, connection);
    }

    [Fact]
    public async Task DeleteAsync_KeepsRuns_AndWritesTheDeletionRowWithActorAndSnapshot()
    {
        var (definition, _) = await SeedSyncAsync();
        var runs = new SyncRunRepository(DbFactory);
        var earlier = new SyncRun { SyncDefinitionId = definition.Id, StartedAtUtc = DateTime.UtcNow.AddDays(-1) };
        await runs.InsertRunAsync(earlier);
        var actor = Guid.NewGuid();

        Assert.True(await new SyncDefinitionRepository(DbFactory).DeleteAsync(definition.Id, deletedByUserId: actor));

        await using (var db = NewContext())
            Assert.False(await db.SyncDefinitions.AnyAsync());
        var history = await runs.ListRunsAsync(definition.Id, 10);
        Assert.Equal(2, history.Count);
        var deletion = history[0];
        Assert.Equal((SyncRunKind.DefinitionDeleted, actor), (deletion.Kind, deletion.ActorUserId!.Value));
        Assert.Equal(("Projekte", "projekte", "/Vertrieb", SyncMode.Push), (deletion.DisplayName, deletion.LocalPath, deletion.RemotePath, deletion.Mode));
        Assert.Equal(("OneDrive Vertrieb", "onedrive"), (deletion.ConnectionName, deletion.ProviderId));
        Assert.Equal(deletion.Id, Assert.Single(await runs.ListDeletedSyncsAsync()).Id);
    }

    [Fact]
    public async Task DeleteAsync_OfAnImportedSync_AlsoWritesTheDeletionRow()
    {
        var (definition, _) = await SeedSyncAsync(SyncDefinition.LegacyCloudSettingsSource);

        Assert.True(await new SyncDefinitionRepository(DbFactory).DeleteAsync(definition.Id));

        var deleted = Assert.Single(await new SyncRunRepository(DbFactory).ListDeletedSyncsAsync());
        Assert.Equal(definition.Id, deleted.SyncDefinitionId);
    }
}
