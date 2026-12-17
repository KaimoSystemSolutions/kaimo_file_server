using Kaimo_File_Server.Core.Services.Search;
using Kaimo_File_Server.Search;

namespace Kaimo_File_Server.Web.Components.Search;

/// <summary>
/// What "Exclude from search" hides, as the web shows it: a hit, or any folder of the results tree
/// (also one that only leads to hits, or a share root). <see cref="Share"/> and <see cref="Path"/>
/// are web terms: the own home is "user" with a home-relative path.
/// </summary>
public sealed record SearchExcludeTarget(string Share, string Path, string Name, bool IsDirectory)
{
    public static SearchExcludeTarget Of(FileDocument hit)
        => new(hit.ShareName, hit.SharePath.Replace('\\', '/').Trim('/'), hit.FileName, hit.IsDirectory);

    public static SearchExcludeTarget Of(SearchTreeNode node)
        => node.Hit is { } hit ? Of(hit) : new(node.Share, node.SharePath, node.Name, true);

    /// <summary>False for a hit that is hidden already (listed with "Show hidden").</summary>
    public static bool CanExclude(SearchTreeNode node)
        => node.Hit is not { HiddenReason: not SearchHiddenReason.None };
}
