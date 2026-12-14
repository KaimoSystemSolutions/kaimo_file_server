using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Helpers;

namespace Kaimo_File_Server.Core.Services.CloudSync;

/// <summary>
/// Turns delete + create pairs of one run into guessed moves (providers report no stable item
/// ids yet, so a move arrives as both). Display only: the engine already transferred the data.
/// <list type="bullet">
/// <item>Files: same endpoint, size and modification second. Only a unique match pairs; the
/// same file name, then the same extension, breaks a tie. What is left pairs by endpoint, size
/// and file name: cut and paste (and some servers) write a moved file anew, with a new time.
/// Anything still ambiguous stays.</item>
/// <item>Folders: a deleted folder whose former content (from the previous manifest) matches
/// the created rows below exactly one created folder, path for path, becomes one folder move;
/// its children become moved rows for drill-down.</item>
/// </list>
/// </summary>
public static class SyncMovePairing
{
    public sealed record Result(IReadOnlyList<SyncRunItem> Remove, IReadOnlyList<SyncRunItem> Add);

    /// <param name="candidates">Created and deleted rows of one run (others are ignored).</param>
    /// <param name="previousPaths">The previous manifest's paths; null when the run had none.</param>
    public static Result Pair(IReadOnlyList<SyncRunItem> candidates, IEnumerable<string>? previousPaths)
    {
        var remove = new List<SyncRunItem>();
        var add = new List<SyncRunItem>();
        var consumed = new HashSet<SyncRunItem>(ReferenceEqualityComparer.Instance);

        var deletedFolders = candidates.Where(i => i.Action == SyncRunAction.Deleted && i.IsDirectory).ToList();
        if (deletedFolders.Count > 0 && previousPaths is not null)
        {
            var formerContent = Below(deletedFolders.Select(f => f.Path), previousPaths.Select(ShareRelativePath.Normalize));
            PairFolders(candidates, deletedFolders, formerContent, remove, add, consumed);
        }

        PairFiles(candidates, SecondOf, remove, add, consumed);
        PairFiles(candidates, i => Path.GetFileName(i.Path).ToUpperInvariant(), remove, add, consumed);
        return new Result(remove, add);
    }

    private static void PairFolders(
        IReadOnlyList<SyncRunItem> candidates,
        List<SyncRunItem> deletedFolders,
        Dictionary<string, HashSet<string>> formerContent,
        List<SyncRunItem> remove,
        List<SyncRunItem> add,
        HashSet<SyncRunItem> consumed)
    {
        var created = candidates.Where(i => i.Action == SyncRunAction.Created).ToList();
        var createdFolders = created.Where(i => i.IsDirectory).ToList();
        var createdBelow = Below(createdFolders.Select(f => f.Path), created.Select(i => i.Path));

        var matches = deletedFolders.ToDictionary(folder => folder, folder =>
        {
            var content = formerContent[folder.Path];
            return content.Count == 0
                ? []
                : createdFolders.Where(target => target.Direction == folder.Direction
                                                 && createdBelow[target.Path].SetEquals(content)).ToList();
        });

        foreach (var (source, targets) in matches)
        {
            var content = formerContent[source.Path];
            bool unique = targets.Count == 1 && matches.Values.Count(t => t.Contains(targets[0])) == 1;
            if (!unique)
            {
                // Not a move: still worth telling how much the deleted folder held.
                if (content.Count > 0)
                {
                    remove.Add(source);
                    add.Add(Copy(source, row => row.ChildCount = content.Count));
                }
                continue;
            }

            var target = targets[0];
            var children = created.Where(i => i.Path.StartsWith(target.Path + "/", StringComparison.OrdinalIgnoreCase)).ToList();
            remove.AddRange([source, target, .. children]);
            consumed.UnionWith([source, target, .. children]);
            add.Add(Moved(target, source.Path, row =>
            {
                row.ChildCount = content.Count;
                row.ModifiedBeforeUtc = source.ModifiedBeforeUtc;
            }));
            add.AddRange(children.Select(child =>
                Moved(child, source.Path + child.Path[target.Path.Length..], _ => { })));
        }
    }

    /// <param name="trait">What a moved file keeps besides its size; null never matches.</param>
    private static void PairFiles<TTrait>(
        IReadOnlyList<SyncRunItem> candidates,
        Func<SyncRunItem, TTrait> trait,
        List<SyncRunItem> remove,
        List<SyncRunItem> add,
        HashSet<SyncRunItem> consumed)
    {
        var groups = candidates
            .Where(i => !i.IsDirectory && !consumed.Contains(i))
            .Select(i => (Item: i, Key: (i.Direction, Size: SizeOf(i), Trait: trait(i))))
            .Where(x => x.Key.Size is not null && x.Key.Trait is not null)
            .GroupBy(x => x.Key, x => x.Item);
        foreach (var group in groups)
        {
            var deleted = group.Where(i => i.Action == SyncRunAction.Deleted).ToList();
            var created = group.Where(i => i.Action == SyncRunAction.Created).ToList();
            foreach (var (source, target) in Match(deleted, created))
            {
                remove.AddRange([source, target]);
                consumed.UnionWith([source, target]);
                add.Add(Moved(target, source.Path, row =>
                {
                    row.SizeBefore = source.SizeBefore;
                    row.ModifiedBeforeUtc = source.ModifiedBeforeUtc;
                }));
            }
        }
    }

    private static IEnumerable<(SyncRunItem Source, SyncRunItem Target)> Match(
        List<SyncRunItem> deleted, List<SyncRunItem> created)
    {
        if (deleted.Count == 0 || created.Count == 0)
            yield break;
        if (deleted.Count == 1 && created.Count == 1)
        {
            yield return (deleted[0], created[0]);
            yield break;
        }

        var tieBreakers = new Func<SyncRunItem, string>[]
        {
            i => Path.GetFileName(i.Path),
            i => Path.GetExtension(i.Path)
        };
        foreach (var key in tieBreakers)
        {
            var sources = UniqueBy(deleted, key);
            var targets = UniqueBy(created, key);
            foreach (var (name, source) in sources)
            {
                if (!targets.TryGetValue(name, out var target))
                    continue;
                deleted.Remove(source);
                created.Remove(target);
                yield return (source, target);
            }
        }
    }

    private static Dictionary<string, SyncRunItem> UniqueBy(List<SyncRunItem> items, Func<SyncRunItem, string> key)
        => items.GroupBy(key, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single(), StringComparer.OrdinalIgnoreCase);

    /// <summary>For each folder, the paths below it (relative to the folder).</summary>
    private static Dictionary<string, HashSet<string>> Below(IEnumerable<string> folders, IEnumerable<string> paths)
    {
        var below = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in folders)
            below.TryAdd(folder, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var lookup = below.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (string path in paths)
            for (int cut = path.LastIndexOf('/'); cut > 0; cut = path.LastIndexOf('/', cut - 1))
                if (lookup.TryGetValue(path.AsSpan(0, cut), out var set))
                    set.Add(path[(cut + 1)..]);
        return below;
    }

    private static long? SizeOf(SyncRunItem i) => i.Action == SyncRunAction.Deleted ? i.SizeBefore : i.SizeAfter;

    private static long? SecondOf(SyncRunItem i)
        => (i.Action == SyncRunAction.Deleted ? i.ModifiedBeforeUtc : i.ModifiedAfterUtc)?.Ticks / TimeSpan.TicksPerSecond;

    private static SyncRunItem Moved(SyncRunItem target, string oldPath, Action<SyncRunItem> adjust)
        => Copy(target, row =>
        {
            row.Action = SyncRunAction.Moved;
            row.OldPath = oldPath;
            row.MoveConfidence = SyncMoveConfidence.Guessed;
            adjust(row);
        });

    private static SyncRunItem Copy(SyncRunItem source, Action<SyncRunItem> adjust)
    {
        var row = new SyncRunItem
        {
            RunId = source.RunId,
            SyncDefinitionId = source.SyncDefinitionId,
            Path = source.Path,
            OldPath = source.OldPath,
            IsDirectory = source.IsDirectory,
            ChildCount = source.ChildCount,
            Action = source.Action,
            Direction = source.Direction,
            SizeBefore = source.SizeBefore,
            SizeAfter = source.SizeAfter,
            ModifiedBeforeUtc = source.ModifiedBeforeUtc,
            ModifiedAfterUtc = source.ModifiedAfterUtc
        };
        adjust(row);
        return row;
    }
}
