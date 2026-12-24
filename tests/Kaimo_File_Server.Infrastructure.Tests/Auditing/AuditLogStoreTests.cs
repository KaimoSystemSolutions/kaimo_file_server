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

    // The new place of a moved file is as good a way to look for it as the old one.
    [Fact]
    public async Task Query_TargetFindsAlsoWhereAFileWent()
    {
        var moved = FileEntry(AuditAction.Moved, "docs/a.txt", 0, "docs/archive/a.txt");
        var renamedUser = Entry(target: "bert");
        renamedUser.After = "archive";
        await Store.SaveAsync([moved, renamedUser]);

        Assert.Equal(["docs/a.txt"], await TargetsAsync(new(Target: "archive")));
    }

    // ── groups ──

    private static AuditEntry FileEntry(AuditAction action, string target, double secondsAgo, string? after = null, string actor = "anna") => new()
    {
        AtUtc = Now.AddSeconds(-secondsAgo), ActorName = actor, Action = action, TargetType = AuditTargetType.FileOrFolder,
        TargetId = "docs", TargetName = target, After = after,
    };

    private async Task<List<AuditGroup>> AllGroupsAsync(int pageSize, AuditLogQuery? query = null)
    {
        var groups = new List<AuditGroup>();
        AuditCursor? cursor = null;
        do
        {
            var page = await Store.QueryGroupsAsync(query ?? new AuditLogQuery(), cursor, pageSize);
            Assert.InRange(page.Groups.Count, 1, pageSize);
            groups.AddRange(page.Groups);
            cursor = page.Next;
        } while (cursor is not null);
        return groups;
    }

    [Fact]
    public async Task Groups_ReadPastALongSeries_ToFillThePage()
    {
        await Store.SaveAsync(
        [
            .. Enumerable.Range(0, 1000).Select(i => FileEntry(AuditAction.Created, $"docs/A/{i}.txt", i)),
            .. Enumerable.Range(0, 5).Select(i => Entry(target: $"t{i}", minutesAgo: 60 + i)),
        ]);

        var page = await Store.QueryGroupsAsync(new AuditLogQuery(), null, 3);

        Assert.Equal(["docs/A/", "t0", "t1"], page.Groups.Select(g => g.TargetName));
        Assert.Equal(1000, page.Groups[0].Objects);
        Assert.Equal(["t2", "t3", "t4"], (await Store.QueryGroupsAsync(new AuditLogQuery(), page.Next, 3)).Groups.Select(g => g.TargetName));
    }

    // A page must neither lose nor repeat an operation, whatever the pages cut through.
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(50)]
    public async Task GroupPages_ShowEveryEntryOnce(int pageSize)
    {
        await Store.SaveAsync([.. Enumerable.Range(0, 300).Select(i => FileEntry(
            i % 7 == 0 ? AuditAction.Deleted : AuditAction.Created, $"docs/{i % 4}/{i}.txt", i * 40, actor: i % 3 == 0 ? "anna" : "bert"))]);

        var ids = (await AllGroupsAsync(pageSize)).SelectMany(g => g.Entries).Select(e => e.Id).ToList();

        Assert.Equal(300, ids.Distinct().Count());
        Assert.Equal(300, ids.Count);
    }

    // Cut into halves, a save would appear as two renames.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task GroupPages_DoNotCutThroughASave(int pageSize)
    {
        var entries = new List<AuditEntry>();
        for (var i = 0; i < 6; i++)
        {
            // Different folders keep the saves from becoming one series.
            entries.Add(FileEntry(AuditAction.Renamed, $"docs/{i}/r.docx", i * 10 + 3, $"docs/{i}/~WRL1.tmp"));
            entries.Add(FileEntry(AuditAction.Renamed, $"docs/{i}/~WRD0.tmp", i * 10 + 2, $"docs/{i}/r.docx"));
            entries.Add(FileEntry(AuditAction.Deleted, $"docs/{i}/~WRL1.tmp", i * 10 + 1));
        }
        await Store.SaveAsync(entries);

        var groups = await AllGroupsAsync(pageSize);

        Assert.Equal(Enumerable.Range(0, 6).Select(i => (AuditAction.Changed, $"docs/{i}/r.docx")), groups.Select(g => (g.Action, g.TargetName)));
    }

    // A series longer than what one page reads continues on the next one instead of loading for ever.
    [Fact]
    public async Task Groups_ReadALimitedNumberOfEntries()
    {
        await Store.SaveAsync([.. Enumerable.Range(0, AuditLogStore.MaxEntriesPerPage + 10).Select(i => FileEntry(AuditAction.Created, $"docs/A/{i}.txt", i))]);

        var first = await Store.QueryGroupsAsync(new AuditLogQuery(), null, 50);
        var second = await Store.QueryGroupsAsync(new AuditLogQuery(), first.Next, 50);

        Assert.Equal(AuditLogStore.MaxEntriesPerPage, Assert.Single(first.Groups).Objects);
        Assert.Equal((10, null), (Assert.Single(second.Groups).Objects, second.Next));
    }

    // What a program saved through a rename is listed as a change, so the filter must find it too.
    [Fact]
    public async Task Groups_FilteredByChanged_IncludeSavesThroughARename()
    {
        await Store.SaveAsync(
        [
            FileEntry(AuditAction.Renamed, "docs/r.docx", 3, "docs/~WRL1.tmp"),
            FileEntry(AuditAction.Renamed, "docs/~WRD0.tmp", 2, "docs/r.docx"),
            FileEntry(AuditAction.Renamed, "docs/x.txt", 100, "docs/y.txt"),
            FileEntry(AuditAction.Changed, "docs/z.txt", 500),
            Entry(target: "setting"),
        ]);

        var groups = await AllGroupsAsync(10, new AuditLogQuery(Action: AuditAction.Changed));

        Assert.Equal(["docs/r.docx", "docs/z.txt"], groups.Select(g => g.TargetName));
        Assert.All(groups, g => Assert.Equal(AuditAction.Changed, g.Action));
        // The export stays exact: it lists what is stored under the action.
        Assert.Equal(["docs/z.txt"], await TargetsAsync(new(Action: AuditAction.Changed)));
    }

    // Whoever looks for deleted files should not wade through the temporary files of every save.
    [Fact]
    public async Task Groups_FilteredByDeleted_LeaveOutTheStepsOfASave()
    {
        await Store.SaveAsync(
        [
            FileEntry(AuditAction.Renamed, "docs/r.docx", 3, "docs/~WRL1.tmp"),
            FileEntry(AuditAction.Renamed, "docs/~WRD0.tmp", 2, "docs/r.docx"),
            FileEntry(AuditAction.Deleted, "docs/~WRL1.tmp", 1),
            FileEntry(AuditAction.Deleted, "docs/a.txt", 100),
        ]);

        Assert.Equal(["docs/a.txt"], (await AllGroupsAsync(10, new AuditLogQuery(Action: AuditAction.Deleted))).Select(g => g.TargetName));
    }

    // A filter must show exactly the rows it leaves of the unfiltered list, however a program saves.
    [Theory]
    [InlineData(AuditAction.Created)]
    [InlineData(AuditAction.Changed)]
    [InlineData(AuditAction.Renamed)]
    [InlineData(AuditAction.Deleted)]
    [InlineData(AuditAction.Recycled)]
    public async Task Groups_FilteredByAnAction_AreTheRowsOfTheUnfilteredList(AuditAction action)
    {
        await Store.SaveAsync(
        [
            // Keeps a backup copy, writes the document anew and drops the copy.
            FileEntry(AuditAction.Renamed, "docs/plan.dwg", 13, "docs/plan.bak"),
            FileEntry(AuditAction.Created, "docs/plan.dwg", 12),
            FileEntry(AuditAction.Changed, "docs/plan.dwg", 11),
            FileEntry(AuditAction.Deleted, "docs/plan.bak", 10),
            FileEntry(AuditAction.Renamed, "docs/b/plan.dwg", 13, "docs/b/plan.bak"),
            FileEntry(AuditAction.Created, "docs/b/plan.dwg", 12),
            FileEntry(AuditAction.Recycled, "docs/b/plan.bak", 11, "docs/.RECYCLE_BIN/b/plan.bak"),
            // Named right after it was created.
            FileEntry(AuditAction.Created, "docs/New folder/", 9),
            FileEntry(AuditAction.Renamed, "docs/New folder/", 8, "docs/Offers/"),
            FileEntry(AuditAction.Created, "docs/1.txt", 1000),
            FileEntry(AuditAction.Changed, "docs/2.txt", 2000),
            FileEntry(AuditAction.Renamed, "docs/3.txt", 3000, "docs/4.txt"),
            FileEntry(AuditAction.Deleted, "docs/5.txt", 4000),
            FileEntry(AuditAction.Recycled, "docs/6.txt", 5000, "docs/.RECYCLE_BIN/6.txt"),
        ]);

        var all = (await AllGroupsAsync(50)).Where(g => g.Action == action).Select(Describe).ToList();
        var filtered = (await AllGroupsAsync(50, new AuditLogQuery(Action: action))).Select(Describe);

        Assert.NotEmpty(all);
        Assert.Equal(all, filtered);

        static string Describe(AuditGroup g) => $"{g.Action} {g.TargetName} -> {g.NewName} [{string.Join(",", g.Entries.Select(e => e.Id))}]";
    }

    // The same for steps in any order, also where the pages cut through the log.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Groups_FilteredByAnAction_AreTheRowsOfTheUnfilteredList_ForAnyLog(int seed)
    {
        var random = new Random(seed);
        string[] names = ["docs/a.txt", "docs/a.bak", "docs/a.tmp", "docs/b.txt"];
        AuditAction[] actions = [AuditAction.Created, AuditAction.Changed, AuditAction.Renamed, AuditAction.Deleted, AuditAction.Recycled];
        double secondsAgo = 0;
        await Store.SaveAsync([.. Enumerable.Range(0, 400).Select(_ =>
        {
            secondsAgo += random.Next(10) == 0 ? 400 : random.Next(1, 15);
            var action = actions[random.Next(actions.Length)];
            return FileEntry(action, names[random.Next(names.Length)], secondsAgo,
                action is AuditAction.Renamed or AuditAction.Recycled ? names[random.Next(names.Length)] : null);
        })]);
        var all = (await Store.QueryGroupsAsync(new AuditLogQuery(), null, 400)).Groups;

        foreach (var action in actions)
        {
            var expected = all.Where(g => g.Action == action).Select(Ids).ToList();
            Assert.NotEmpty(expected);
            Assert.Equal(expected, (await Store.QueryGroupsAsync(new AuditLogQuery(Action: action), null, 400)).Groups.Select(Ids));
            // A series may continue on the next page, but no entry gets lost or shows up twice.
            Assert.Equal(string.Join(",", expected),
                string.Join(",", (await AllGroupsAsync(3, new AuditLogQuery(Action: action))).Select(Ids)));
        }

        static string Ids(AuditGroup g) => string.Join(",", g.Entries.Select(e => e.Id));
    }

    // A page filled with entries the filter hides must not look like the end of the log.
    [Fact]
    public async Task Groups_SkipStretchesWithoutAMatch()
    {
        await Store.SaveAsync(
        [
            .. Enumerable.Range(0, AuditLogStore.MaxEntriesPerPage + 10).Select(i => FileEntry(AuditAction.Renamed, $"docs/{i}.txt", i, $"docs/n{i}.txt")),
            FileEntry(AuditAction.Deleted, "docs/a.txt", 100_000),
        ]);

        var page = await Store.QueryGroupsAsync(new AuditLogQuery(Action: AuditAction.Deleted), null, 10);

        Assert.Equal((1, null), (page.Groups.Count, page.Next));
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
