using Kaimo_File_Server.Core.Services.Search;

namespace Kaimo_File_Server.Search;

/// <summary>
/// Applies a user's <see cref="SearchExclusionSet"/> around an engine call: the engine leaves the
/// hidden paths out in its query (so they never eat the hit cap), and the returned hits are marked
/// (with "Show hidden") or, as a safety net, dropped (without).
/// </summary>
internal static class SearchHiddenFilter
{
    /// <summary>What the engine must be asked for. <paramref name="set"/> is already scoped.</summary>
    internal static (bool IncludeRecycleBin, IReadOnlyList<SearchExclusionEntry> Excluded) Plan(
        SearchExclusionSet set, bool includeHidden, bool recycleScope)
        => includeHidden
            ? (true, Array.Empty<SearchExclusionEntry>())
            : (recycleScope || !set.HideRecycleBin, set.Entries);

    internal static List<FileDocument> Apply(
        List<FileDocument> hits, SearchExclusionSet set, bool includeHidden, bool recycleScope)
    {
        foreach (var hit in hits)
        {
            var reason = set.Classify(hit.ShareName, hit.SharePath);
            // Searching inside a recycle bin always shows its contents.
            hit.HiddenReason = recycleScope && reason == SearchHiddenReason.RecycleBin ? SearchHiddenReason.None : reason;
        }
        return includeHidden ? hits : hits.Where(h => h.HiddenReason == SearchHiddenReason.None).ToList();
    }
}
