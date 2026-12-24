using Kaimo_File_Server.Core.Domain.Auditing;

namespace Kaimo_File_Server.Infrastructure.Auditing;

/// <summary>
/// Puts file operations together for reading; what is stored stays one entry per operation.
/// First the steps of one save become one change (<see cref="AuditOperations"/>), then similar
/// operations of one user become a series.
/// </summary>
public static class AuditGrouping
{
    /// <summary>How long after its first step a save may still take in another one.</summary>
    public static readonly TimeSpan SaveWindow = TimeSpan.FromSeconds(30);

    /// <summary>The longest pause within a series. The operations of one sync run belong together anyway.</summary>
    private static readonly TimeSpan SeriesPause = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The actions that can be steps of a save. All of them must be read to tell which entries
    /// belong to one.
    /// </summary>
    internal static readonly AuditAction[] SaveSteps =
        [AuditAction.Created, AuditAction.Changed, AuditAction.Renamed, AuditAction.Recycled, AuditAction.Deleted];

    /// <summary>
    /// The actions of which every row with <paramref name="action"/> has at least one entry: the
    /// action itself, or a rename where a save became a change.
    /// </summary>
    internal static AuditAction[] EntriesOfEvery(AuditAction action)
        => action == AuditAction.Changed ? [action, AuditAction.Renamed] : [action];

    /// <summary>Whether the entry is about the content of a share, not about its permissions.</summary>
    internal static bool IsFileOperation(AuditEntry entry) => entry.TargetType == AuditTargetType.FileOrFolder
        && (SaveSteps.Contains(entry.Action) || entry.Action is AuditAction.Moved or AuditAction.RestoredFromRecycleBin
            or AuditAction.VersionRestored or AuditAction.ArchiveExtracted or AuditAction.BackupRestored
            or AuditAction.DeletedPartly or AuditAction.ArchiveExtractedPartly or AuditAction.BackupRestoredPartly);

    /// <summary>Rows for entries that are sorted newest first, in the same order. Every entry is in exactly one.</summary>
    public static List<AuditGroup> Group(IReadOnlyList<AuditEntry> newestFirst)
    {
        var all = new List<List<AuditOperations.Operation>>();
        var latest = new Dictionary<(AuditScope, AuditAction, string), List<AuditOperations.Operation>>();
        foreach (var operation in OperationsOf(newestFirst))
        {
            var entry = operation.Entries[0];
            if (!IsFileOperation(entry))
            {
                all.Add([operation]);
                continue;
            }
            var isRun = entry.CorrelationId is not null;
            var key = (AuditScope.Of(entry), operation.Action, isRun ? "" : TopFolder(operation.Target));
            if (latest.TryGetValue(key, out var series) && (isRun || operation.StartedAt - series[^1].EndedAt <= SeriesPause))
                series.Add(operation);
            else
                all.Add(latest[key] = [operation]);
        }
        return [.. all.Select(ToGroup).OrderByDescending(g => g.Newest.AtUtc).ThenByDescending(g => g.Newest.Id)];
    }

    /// <summary>
    /// The last place at or before <paramref name="index"/> where the list can be cut without
    /// separating the steps of a save, or <paramref name="index"/> itself when there is none.
    /// </summary>
    public static int CutBefore(IReadOnlyList<AuditEntry> newestFirst, int index)
    {
        var places = newestFirst.Select((entry, place) => (entry, place)).ToDictionary(x => x.entry, x => x.place);
        var saves = OperationsOf(newestFirst).Where(o => o.Entries.Count > 1)
            .Select(o => (Newest: o.Entries.Min(e => places[e]), Oldest: o.Entries.Max(e => places[e])))
            .OrderByDescending(s => s.Oldest).ThenByDescending(s => s.Newest);
        var cut = index;
        foreach (var save in saves)
            if (save.Newest < cut && cut <= save.Oldest)
                cut = save.Newest;
        return cut > 0 ? cut : index;
    }

    private static IEnumerable<AuditOperations.Operation> OperationsOf(IReadOnlyList<AuditEntry> newestFirst)
    {
        var operations = new AuditOperations();
        for (var i = newestFirst.Count - 1; i >= 0; i--)
            operations.Add(newestFirst[i]);
        return operations.All;
    }

    private static AuditGroup ToGroup(List<AuditOperations.Operation> series)
    {
        var targets = series.Select(o => o.Target).Distinct().ToList();
        var newNames = series.Select(o => o.NewName).OfType<string>().Distinct().ToList();
        return new AuditGroup(
            series[0].Action,
            CommonName(targets),
            newNames.Count == 0 ? null : CommonName(newNames),
            targets.Count,
            targets.Any(t => t.EndsWith('/')),
            [.. series.SelectMany(o => o.Entries).OrderByDescending(e => e.AtUtc).ThenByDescending(e => e.Id)]);
    }

    /// <summary>The first folder below the share, or "" for what lies directly in it.</summary>
    private static string TopFolder(string name)
    {
        var parts = name.Split('/', 3);
        return parts.Length == 3 ? parts[1] : "";
    }

    /// <summary>The name itself if there is only one, else the folder all of them lie in.</summary>
    private static string CommonName(List<string> names)
    {
        if (names.Count == 1)
            return names[0];
        var common = names[0].AsSpan();
        foreach (var name in names)
            common = common[..common.CommonPrefixLength(name)];
        var folder = common[..(common.LastIndexOf('/') + 1)];
        // Only a renamed share leaves nothing in common.
        return folder.IsEmpty ? names[^1] : folder.ToString();
    }
}
