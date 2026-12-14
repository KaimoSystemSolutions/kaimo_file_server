using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Infrastructure.Repositories.ExternalStorage;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Repositories.ExternalStorage;

/// <summary>Sync run history against the real EF schema (Sqlite).</summary>
public sealed class SyncRunRepositoryTests : DatabaseTestBase
{
    private static readonly DateTime T0 = new(2026, 12, 1, 2, 0, 0, DateTimeKind.Utc);

    private SyncRunRepository Repo() => new(DbFactory);

    private static SyncRun Run(Guid definitionId, DateTime startedAt, SyncRunKind kind = SyncRunKind.Run) => new()
    {
        SyncDefinitionId = definitionId,
        Kind = kind,
        Status = SyncRunStatus.Running,
        StartedAtUtc = startedAt,
        DisplayName = "Projects",
        Mode = SyncMode.TwoWay,
        LocalShareId = Guid.NewGuid(),
        LocalPath = "projects",
        RemotePath = "/team",
        ConnectionName = "OneDrive",
        ProviderId = "onedrive"
    };

    private static SyncRunItem Item(SyncRun run, string path, SyncRunAction action = SyncRunAction.Created) => new()
    {
        RunId = run.Id,
        SyncDefinitionId = run.SyncDefinitionId,
        Path = path,
        Action = action,
        Direction = SyncRunDirection.ToRemote,
        SizeAfter = 10
    };

    [Fact]
    public async Task InsertRun_ThenComplete_PersistsSnapshotStatusAndCounters()
    {
        var run = Run(Guid.NewGuid(), T0);
        await Repo().InsertRunAsync(run);

        run.Status = SyncRunStatus.PartiallyFailed;
        run.FinishedAtUtc = T0.AddMinutes(4);
        run.CreatedToRemote = 3;
        run.DeletedLocal = 2;
        run.FailureCount = 1;
        run.BytesUploaded = 1234;
        run.ItemsTruncated = true;
        await Repo().CompleteRunAsync(run);

        var stored = await Repo().GetRunAsync(run.Id);
        Assert.NotNull(stored);
        Assert.Equal(SyncRunStatus.PartiallyFailed, stored!.Status);
        Assert.Equal(T0.AddMinutes(4), stored.FinishedAtUtc);
        Assert.Equal(3, stored.CreatedToRemote);
        Assert.Equal(2, stored.DeletedLocal);
        Assert.Equal(1234, stored.BytesUploaded);
        Assert.True(stored.ItemsTruncated);
        Assert.Equal("Projects", stored.DisplayName);
        Assert.Equal("onedrive", stored.ProviderId);
    }

    [Fact]
    public async Task CompleteRun_WhenTheStartInsertWasLost_InsertsTheRow()
    {
        var run = Run(Guid.NewGuid(), T0);
        run.Status = SyncRunStatus.Succeeded;

        await Repo().CompleteRunAsync(run);

        Assert.Equal(SyncRunStatus.Succeeded, (await Repo().GetRunAsync(run.Id))!.Status);
    }

    [Fact]
    public async Task Runs_NeedNoExistingSyncDefinition()
    {
        // No foreign key: history must outlive the definition.
        var run = Run(Guid.NewGuid(), T0);

        await Repo().InsertRunAsync(run);
        await Repo().InsertItemsAsync([Item(run, "projects/a.txt")]);

        Assert.Single(await Repo().GetItemsAsync(run.Id));
    }

    [Fact]
    public async Task InsertItems_AssignsIds()
    {
        var run = Run(Guid.NewGuid(), T0);
        await Repo().InsertRunAsync(run);
        var items = new[] { Item(run, "projects/a.txt"), Item(run, "projects/b.txt") };

        await Repo().InsertItemsAsync(items);

        Assert.All(items, item => Assert.True(item.Id > 0));
        Assert.Equal(["projects/a.txt", "projects/b.txt"],
            (await Repo().GetItemsAsync(run.Id)).Select(i => i.Path).Order());
    }

    [Fact]
    public async Task ReplaceItems_RemovesAndAddsInOneSave()
    {
        var run = Run(Guid.NewGuid(), T0);
        await Repo().InsertRunAsync(run);
        var deleted = Item(run, "projects/old.txt", SyncRunAction.Deleted);
        var created = Item(run, "projects/new.txt");
        var other = Item(run, "projects/keep.txt");
        await Repo().InsertItemsAsync([deleted, created, other]);

        var moved = Item(run, "projects/new.txt", SyncRunAction.Moved);
        moved.OldPath = "projects/old.txt";
        moved.MoveConfidence = SyncMoveConfidence.Guessed;
        await Repo().ReplaceItemsAsync([deleted.Id, created.Id], [moved]);

        var items = await Repo().GetItemsAsync(run.Id);
        Assert.Equal(2, items.Count);
        var stored = Assert.Single(items, i => i.Action == SyncRunAction.Moved);
        Assert.Equal("projects/old.txt", stored.OldPath);
        Assert.Equal(SyncMoveConfidence.Guessed, stored.MoveConfidence);
    }

    [Fact]
    public async Task ListRuns_ReturnsOnlyThatDefinition_NewestFirst_Capped()
    {
        var definitionId = Guid.NewGuid();
        for (int i = 0; i < 5; i++)
            await Repo().InsertRunAsync(Run(definitionId, T0.AddHours(i)));
        await Repo().InsertRunAsync(Run(Guid.NewGuid(), T0.AddHours(10)));

        var runs = await Repo().ListRunsAsync(definitionId, take: 3);

        Assert.Equal([T0.AddHours(4), T0.AddHours(3), T0.AddHours(2)], runs.Select(r => r.StartedAtUtc));
    }

    [Fact]
    public async Task ListRuns_OnlyWithChanges_LeavesOutRunsWithNothingToShow()
    {
        var definitionId = Guid.NewGuid();
        async Task<Guid> Add(int hour, Action<SyncRun>? set = null, SyncRunKind kind = SyncRunKind.Run)
        {
            var run = Run(definitionId, T0.AddHours(hour), kind);
            run.Status = SyncRunStatus.Succeeded;
            set?.Invoke(run);
            await Repo().InsertRunAsync(run);
            return run.Id;
        }
        var changed = await Add(1, run => run.MovedGuessed = 1);
        await Add(2);
        var failedItem = await Add(3, run => run.FailureCount = 1);
        var interrupted = await Add(4, run => run.Status = SyncRunStatus.Interrupted);
        var noDetails = await Add(5, run => run.HasItemDetails = false);
        var deletion = await Add(6, kind: SyncRunKind.DefinitionDeleted);

        var runs = await Repo().ListRunsAsync(definitionId, take: 10, onlyWithChanges: true);

        Assert.Equal([deletion, noDetails, interrupted, failedItem, changed], runs.Select(r => r.Id));
        Assert.Equal(6, (await Repo().ListRunsAsync(definitionId, take: 10)).Count);
    }

    [Fact]
    public async Task PathHistory_MatchesCurrentAndFormerPath_NewestFirst()
    {
        var definitionId = Guid.NewGuid();
        var first = Run(definitionId, T0);
        var second = Run(definitionId, T0.AddDays(1));
        var foreign = Run(Guid.NewGuid(), T0.AddDays(2));
        foreach (var run in new[] { first, second, foreign })
            await Repo().InsertRunAsync(run);
        var moved = Item(second, "projects/b.txt", SyncRunAction.Moved);
        moved.OldPath = "projects/a.txt";
        await Repo().InsertItemsAsync([
            Item(first, "projects/a.txt"),
            moved,
            Item(foreign, "projects/a.txt"),
            Item(first, "projects/other.txt")
        ]);

        var history = await Repo().GetPathHistoryAsync(definitionId, "projects/a.txt", take: 20);

        Assert.Equal([second.Id, first.Id], history.Select(h => h.RunId));
        Assert.Equal(T0.AddDays(1), history[0].StartedAtUtc);
    }

    [Fact]
    public async Task DeleteItemsBefore_RemovesOnlyDetailsOfOldRuns_InBatches()
    {
        var definitionId = Guid.NewGuid();
        var old = Run(definitionId, T0);
        var recent = Run(definitionId, T0.AddDays(100));
        await Repo().InsertRunAsync(old);
        await Repo().InsertRunAsync(recent);
        await Repo().InsertItemsAsync(Enumerable.Range(0, 5).Select(i => Item(old, $"projects/{i}")).ToList());
        await Repo().InsertItemsAsync([Item(recent, "projects/new")]);

        Assert.Equal(3, await Repo().DeleteItemsBeforeAsync(T0.AddDays(1), batchSize: 3));
        Assert.Equal(2, await Repo().DeleteItemsBeforeAsync(T0.AddDays(1), batchSize: 3));
        Assert.Equal(0, await Repo().DeleteItemsBeforeAsync(T0.AddDays(1), batchSize: 3));

        Assert.Empty(await Repo().GetItemsAsync(old.Id));
        Assert.Single(await Repo().GetItemsAsync(recent.Id));
        Assert.NotNull(await Repo().GetRunAsync(old.Id));
    }

    [Fact]
    public async Task DeleteRunsBefore_RemovesOldRunsWithTheirDetails()
    {
        var definitionId = Guid.NewGuid();
        var old = Run(definitionId, T0);
        var recent = Run(definitionId, T0.AddDays(400));
        await Repo().InsertRunAsync(old);
        await Repo().InsertRunAsync(recent);
        await Repo().InsertItemsAsync([Item(old, "projects/a")]);

        Assert.Equal(1, await Repo().DeleteRunsBeforeAsync(T0.AddDays(1), batchSize: 100));

        Assert.Null(await Repo().GetRunAsync(old.Id));
        Assert.NotNull(await Repo().GetRunAsync(recent.Id));
        await using var db = NewContext();
        Assert.Equal(0, await db.SyncRunItems.CountAsync());
    }

    [Fact]
    public async Task ListDeletedSyncs_ReturnsDeletionRowsOfSyncsThatNoLongerExist()
    {
        var share = SeedShare("deleted-syncs");
        var connection = new StorageConnection
        {
            ProviderId = "onedrive", Name = "c", State = StorageConnectionState.Ready, ConcurrencyVersion = 1
        };
        var existing = new SyncDefinition { ConnectionId = connection.Id, LocalShareId = share.Id, LocalPath = "kept" };
        await using (var db = NewContext())
        {
            db.StorageConnections.Add(connection);
            db.SyncDefinitions.Add(existing);
            await db.SaveChangesAsync();
        }
        var gone = Run(Guid.NewGuid(), T0, SyncRunKind.DefinitionDeleted);
        await Repo().InsertRunAsync(gone);
        await Repo().InsertRunAsync(Run(gone.SyncDefinitionId, T0.AddMinutes(-5)));
        await Repo().InsertRunAsync(Run(existing.Id, T0, SyncRunKind.DefinitionDeleted));

        var deleted = await Repo().ListDeletedSyncsAsync();

        Assert.Equal(gone.Id, Assert.Single(deleted).Id);
    }
}
