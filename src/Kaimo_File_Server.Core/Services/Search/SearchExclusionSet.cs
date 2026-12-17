using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Search;

namespace Kaimo_File_Server.Core.Services.Search;

/// <summary>One hidden file or folder, resolved to its share name for the search engines.</summary>
public sealed record SearchExclusionEntry(
    Guid Id, Guid ShareId, string ShareName, string Path, bool IsDirectory, bool ForEveryone);

/// <summary>
/// Everything one user's search hides by default: their own entries, the entries for everyone, and
/// (unless they opted out) the recycle bins. Paths match case-insensitively like ACL paths and SMB
/// clients; an entry covers itself and everything below it.
/// </summary>
public sealed class SearchExclusionSet
{
    /// <summary>No entries; recycle bins hidden (the default before anything is stored).</summary>
    public static readonly SearchExclusionSet Default = new([], hideRecycleBin: true);

    public SearchExclusionSet(IReadOnlyList<SearchExclusionEntry> entries, bool hideRecycleBin)
    {
        Entries = entries;
        HideRecycleBin = hideRecycleBin;
    }

    public IReadOnlyList<SearchExclusionEntry> Entries { get; }

    public bool HideRecycleBin { get; }

    /// <summary>
    /// The set for a search scope: only entries of the scoped share, and none that covers the scope
    /// itself — searching inside a hidden folder shows its content, like searching inside a recycle
    /// bin shows the bin. Without a share scope the set is returned unchanged.
    /// </summary>
    public SearchExclusionSet ForScope(string? shareName, string? pathPrefix)
    {
        if (string.IsNullOrWhiteSpace(shareName))
            return this;

        var scope = ShareRelativePath.Normalize(pathPrefix);
        var kept = Entries
            .Where(e => string.Equals(e.ShareName, shareName, StringComparison.OrdinalIgnoreCase)
                        && !Covers(e.Path, scope))
            .ToList();
        return new SearchExclusionSet(kept, HideRecycleBin);
    }

    /// <summary>
    /// Why a hit is hidden by default: an entry for everyone wins over an own entry, both over the
    /// recycle bin (any ".RECYCLE_BIN" segment; only the share's/home's own bin is indexed).
    /// </summary>
    public SearchHiddenReason Classify(string shareName, string sharePath)
    {
        var path = ShareRelativePath.Normalize(sharePath);
        var reason = SearchHiddenReason.None;
        foreach (var entry in Entries)
        {
            if (!string.Equals(entry.ShareName, shareName, StringComparison.OrdinalIgnoreCase)
                || !Covers(entry.Path, path))
                continue;
            if (entry.ForEveryone)
                return SearchHiddenReason.Everyone;
            reason = SearchHiddenReason.Own;
        }

        if (reason == SearchHiddenReason.None && HideRecycleBin && IsInRecycleBin(path))
            reason = SearchHiddenReason.RecycleBin;
        return reason;
    }

    /// <summary>Whether an entry at <paramref name="entryPath"/> covers <paramref name="path"/>.</summary>
    public static bool Covers(string entryPath, string path)
        => entryPath.Length == 0 || ShareRelativePath.IsSameOrDescendant(entryPath, path);

    internal static bool IsInRecycleBin(string path)
        => path.Split('/').Any(s => s.Equals(ShareEntryPolicy.RecycleBinName, StringComparison.OrdinalIgnoreCase));
}
