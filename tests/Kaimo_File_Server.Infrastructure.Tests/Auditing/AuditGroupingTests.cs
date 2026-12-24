using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Infrastructure.Auditing;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Auditing;

/// <summary>
/// How single file operations are put together for the list: the steps of one save become one
/// change, and many similar operations of one user become one row.
/// </summary>
public sealed class AuditGroupingTests
{
    private static readonly DateTime Start = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
    private const string Docs = "docs-id";
    private readonly List<AuditEntry> _log = [];

    /// <summary>Appends an entry <paramref name="seconds"/> after the start.</summary>
    private void Add(double seconds, AuditAction action, string target, string? after = null, string? actor = "anna",
        SecurityChannel? channel = SecurityChannel.Smb, Guid? run = null, string share = Docs)
        => _log.Add(new AuditEntry
        {
            Id = _log.Count + 1, AtUtc = Start.AddSeconds(seconds), ActorName = actor, Channel = channel, CorrelationId = run,
            Action = action, TargetType = AuditTargetType.FileOrFolder, TargetId = share, TargetName = target, After = after,
        });

    private List<AuditGroup> Groups()
        => AuditGrouping.Group([.. _log.OrderByDescending(e => e.AtUtc).ThenByDescending(e => e.Id)]);

    /// <summary>"Action target [objects/entries]", newest first.</summary>
    private string[] Lines()
        => Groups().Select(g => $"{g.Action} {g.TargetName} [{g.Objects}/{g.Entries.Count}]").ToArray();

    // ── one save ──

    [Fact]
    public void WordSave_IsOneChange()
    {
        Add(0, AuditAction.Created, "docs/~WRD0000.tmp");
        Add(1, AuditAction.Changed, "docs/~WRD0000.tmp");
        Add(1.1, AuditAction.Renamed, "docs/report.docx", "docs/~WRL0001.tmp");
        Add(1.2, AuditAction.Renamed, "docs/~WRD0000.tmp", "docs/report.docx");
        Add(1.3, AuditAction.Recycled, "docs/~WRL0001.tmp", "docs/.RECYCLE_BIN/~WRL0001.tmp");

        Assert.Equal(["Changed docs/report.docx [1/5]"], Lines());
    }

    // Saved again right after it was created: the creation must not follow the old content.
    [Fact]
    public void WordSaveOfABrandNewFile_StaysApartFromItsCreation()
    {
        Add(0, AuditAction.Created, "docs/report.docx");
        Add(9, AuditAction.Created, "docs/~WRD0000.tmp");
        Add(10, AuditAction.Renamed, "docs/report.docx", "docs/~WRL0001.tmp");
        Add(11, AuditAction.Renamed, "docs/~WRD0000.tmp", "docs/report.docx");
        Add(12, AuditAction.Deleted, "docs/~WRL0001.tmp");

        Assert.Equal(["Changed docs/report.docx [1/4]", "Created docs/report.docx [1/1]"], Lines());
    }

    [Fact]
    public void LibreOfficeSave_IsOneChange()
    {
        Add(0, AuditAction.Created, "docs/lu123.tmp");
        Add(0.5, AuditAction.Renamed, "docs/lu123.tmp", "docs/report.odt");

        Assert.Equal(["Changed docs/report.odt [1/2]"], Lines());
    }

    // Some programs move the document aside and write a new one under its name.
    [Fact]
    public void SaveThatKeepsABackupCopy_IsOneChange()
    {
        Add(0, AuditAction.Renamed, "docs/plan.dwg", "docs/plan.bak");
        Add(1, AuditAction.Created, "docs/plan.dwg");
        Add(2, AuditAction.Changed, "docs/plan.dwg");

        Assert.Equal(["Changed docs/plan.dwg [1/3]"], Lines());
    }

    [Fact]
    public void BrowserDownload_IsACreation()
    {
        Add(0, AuditAction.Created, "docs/Unconfirmed 1.crdownload");
        Add(5, AuditAction.Renamed, "docs/Unconfirmed 1.crdownload", "docs/setup.exe");

        Assert.Equal(["Created docs/setup.exe [1/2]"], Lines());
    }

    [Fact]
    public void CreationWithItsFirstContent_IsOneCreation()
    {
        Add(0, AuditAction.Created, "docs/new.txt");
        Add(2, AuditAction.Changed, "docs/new.txt");

        Assert.Equal(["Created docs/new.txt [1/2]"], Lines());
    }

    // "New folder" is created first and named afterwards.
    [Fact]
    public void ObjectNamedRightAfterItsCreation_IsACreation()
    {
        Add(0, AuditAction.Created, "docs/New folder/");
        Add(8, AuditAction.Renamed, "docs/New folder/", "docs/Offers/");

        Assert.Equal(["Created docs/Offers/ [1/2]"], Lines());
    }

    // A filter may leave only the last step; the temporary name still tells that it was a save.
    [Fact]
    public void LoneRenameOfATemporaryFile_IsAChange_AndKeepsItsStepVisible()
    {
        Add(0, AuditAction.Renamed, "docs/lu123.tmp", "docs/report.odt");

        Assert.Equal(["Changed docs/report.odt [1/1]"], Lines());
        Assert.True(Assert.Single(Groups()).IsSeries);
    }

    [Fact]
    public void RenameLongAfterTheCreation_StaysARename()
    {
        Add(0, AuditAction.Created, "docs/New document.txt");
        Add(45, AuditAction.Renamed, "docs/New document.txt", "docs/notes.txt");

        Assert.Equal(["Renamed docs/New document.txt [1/1]", "Created docs/New document.txt [1/1]"], Lines());
    }

    // Losing the deletion would hide that the earlier content is gone.
    [Fact]
    public void DeletionFollowedByACreation_StaysVisible()
    {
        Add(0, AuditAction.Deleted, "docs/a.txt");
        Add(1, AuditAction.Created, "docs/a.txt");

        Assert.Equal(["Created docs/a.txt [1/1]", "Deleted docs/a.txt [1/1]"], Lines());
    }

    [Fact]
    public void OthersDoNotTakePartInASave()
    {
        Add(0, AuditAction.Renamed, "docs/report.docx", "docs/~WRL0001.tmp");
        Add(1, AuditAction.Created, "docs/report.docx", actor: "bert");

        Assert.Equal(["Created docs/report.docx [1/1]", "Renamed docs/report.docx [1/1]"], Lines());
    }

    // ── series ──

    [Fact]
    public void ManyUploads_AreOneRow_WithTheirCommonFolder()
    {
        for (var i = 0; i < 340; i++)
            Add(i, AuditAction.Created, $"docs/Projekte/2026/{i % 5}/f{i}.txt");

        var group = Assert.Single(Groups());

        Assert.Equal((AuditAction.Created, "docs/Projekte/2026/", 340, false, true),
            (group.Action, group.TargetName, group.Objects, group.HasFolders, group.IsSeries));
        Assert.Equal("docs/Projekte/2026/4/f339.txt", group.Newest.TargetName);
    }

    [Fact]
    public void MovedSeries_NamesBothFolders()
    {
        Add(0, AuditAction.Moved, "docs/A/1.txt", "docs/B/x/1.txt");
        Add(1, AuditAction.Moved, "docs/A/2.txt", "docs/B/y/2.txt");

        var group = Assert.Single(Groups());

        Assert.Equal(("docs/A/", "docs/B/"), (group.TargetName, group.NewName));
    }

    [Fact]
    public void FoldersInASeries_AreToldApart()
    {
        Add(0, AuditAction.Created, "docs/new/");
        Add(1, AuditAction.Created, "docs/new/a.txt");

        var group = Assert.Single(Groups());

        Assert.Equal((2, true, "docs/new/"), (group.Objects, group.HasFolders, group.TargetName));
    }

    [Fact]
    public void RepeatedChangesOfOneFile_NameTheFile()
    {
        Add(0, AuditAction.Changed, "docs/a.txt");
        Add(200, AuditAction.Changed, "docs/a.txt");
        Add(400, AuditAction.Changed, "docs/a.txt");

        Assert.Equal(["Changed docs/a.txt [1/3]"], Lines());
    }

    [Fact]
    public void ALongPause_StartsANewRow()
    {
        Add(0, AuditAction.Created, "docs/a.txt");
        Add(301, AuditAction.Created, "docs/b.txt");

        Assert.Equal(["Created docs/b.txt [1/1]", "Created docs/a.txt [1/1]"], Lines());
    }

    [Fact]
    public void DifferentUserChannelActionShareOrTopFolder_StaysApart()
    {
        Add(0, AuditAction.Created, "docs/A/1.txt");
        Add(1, AuditAction.Created, "docs/A/2.txt", actor: "bert");
        Add(2, AuditAction.Created, "docs/A/3.txt", channel: SecurityChannel.Web);
        Add(3, AuditAction.Deleted, "docs/A/4.txt");
        Add(4, AuditAction.Created, "docs/B/5.txt");
        Add(5, AuditAction.Created, "docs/A/6.txt", share: "other");

        Assert.Equal(6, Groups().Count);
    }

    // Two people working at the same time must not cut each other's rows into pieces.
    [Fact]
    public void InterleavedSeries_AreStillOneRowEach()
    {
        for (var i = 0; i < 10; i++)
            Add(i, AuditAction.Created, $"docs/A/{i}.txt", actor: i % 2 == 0 ? "anna" : "bert");

        Assert.Equal(["Created docs/A/ [5/5]", "Created docs/A/ [5/5]"], Lines());
    }

    // A run may take hours and touch every folder; it is one row per action nevertheless.
    [Fact]
    public void SyncRun_IsOneRowPerAction()
    {
        var run = Guid.NewGuid();
        Add(0, AuditAction.Created, "docs/A/1.txt", channel: null, run: run);
        Add(4000, AuditAction.Recycled, "docs/A/2.txt", "docs/.RECYCLE_BIN/A/2.txt", channel: null, run: run);
        Add(9000, AuditAction.Created, "docs/B/3.txt", channel: null, run: run);
        Add(9001, AuditAction.Created, "docs/B/4.txt", channel: null, run: Guid.NewGuid());

        Assert.Equal(["Created docs/B/4.txt [1/1]", "Created docs/ [2/2]", "Recycled docs/A/2.txt [1/1]"], Lines());
    }

    [Fact]
    public void AdminEvents_StaySingle_AndDoNotCutASeries()
    {
        Add(0, AuditAction.Created, "docs/A/1.txt");
        Add(1, AuditAction.PermissionGranted, "docs/A/1.txt");
        Add(2, AuditAction.PermissionGranted, "docs/A/1.txt");
        Add(3, AuditAction.Created, "docs/A/2.txt");

        Assert.Equal(["Created docs/A/ [2/2]", "PermissionGranted docs/A/1.txt [1/1]", "PermissionGranted docs/A/1.txt [1/1]"], Lines());
    }

    [Fact]
    public void EveryEntry_IsInExactlyOneGroup_NewestFirst()
    {
        var random = new Random(7);
        AuditAction[] actions = [AuditAction.Created, AuditAction.Changed, AuditAction.Renamed, AuditAction.Recycled, AuditAction.Deleted];
        for (var i = 0; i < 500; i++)
        {
            var action = actions[random.Next(actions.Length)];
            Add(i * 3, action, $"docs/{random.Next(3)}/{random.Next(9)}.txt",
                action is AuditAction.Renamed or AuditAction.Recycled ? $"docs/{random.Next(3)}/{random.Next(9)}.txt" : null);
        }

        var groups = Groups();

        Assert.Equal(_log.Select(e => e.Id), groups.SelectMany(g => g.Entries).Select(e => e.Id).Order());
        Assert.All(groups, g => Assert.Equal(g.Entries.OrderByDescending(e => e.Id), g.Entries));
        Assert.Equal(groups.OrderByDescending(g => g.Newest.Id), groups);
    }

    // An incomplete operation must not disappear among the complete ones.
    [Fact]
    public void PartialOperations_AreRowsOfTheirOwn()
    {
        Add(0, AuditAction.Deleted, "docs/a/1/");
        Add(1, AuditAction.DeletedPartly, "docs/a/2/");
        Add(2, AuditAction.Deleted, "docs/a/3/");
        Add(3, AuditAction.DeletedPartly, "docs/a/4/");

        Assert.Equal(["DeletedPartly docs/a/ [2/2]", "Deleted docs/a/ [2/2]"], Lines());
    }
}
