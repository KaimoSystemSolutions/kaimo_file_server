using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Web.Components.ViewModels;

namespace Kaimo_File_Server.Web.Components.Pages.Files.FileBrowser;

// The two phases of a cut within one share: move what can move, then remove copied originals.
public partial class FileBrowser
{
    /// <summary>
    /// Moves the items of a cut whose name is still free in the target folder, like drag and drop:
    /// in one step, keeping times, versions and permissions. Returns the names that could not be
    /// moved and the items whose name is taken there; the caller merges those by copy and delete.
    /// <paramref name="beforeEach"/> runs before each move (progress, cancellation).
    /// </summary>
    internal static async Task<(List<string> Failed, List<FileMetadata> Existing)> MoveCutItemsAsync(
        IReadOnlyList<FileMetadata> items, IEnumerable<FileMetadata> targetEntries,
        Func<FileMetadata, Task<OperationResult>> move, Action<FileMetadata> beforeEach)
    {
        var taken = targetEntries.Select(entry => entry.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var failed = new List<string>();
        var existing = new List<FileMetadata>();
        foreach (var item in items)
        {
            if (taken.Contains(item.Name))
            {
                existing.Add(item);
                continue;
            }
            beforeEach(item);
            if (!(await move(item)).Success)
                failed.Add(item.Name);
        }
        return (failed, existing);
    }

    /// <summary>
    /// Deletes the originals of a cut whose copies all succeeded, innermost first so each folder
    /// is empty when removed. Returns the names that could not be deleted; one failure never stops
    /// the rest, and every copy exists, so nothing is lost. <paramref name="throwIfStopped"/> runs
    /// before each item (cancellation).
    /// </summary>
    internal static async Task<List<string>> DeleteCutOriginalsAsync(
        IReadOnlyList<FileMetadata> items, Func<FileMetadata, Task<OperationResult>> delete, Action throwIfStopped)
    {
        var failed = new List<string>();
        for (var i = items.Count - 1; i >= 0; i--)
        {
            throwIfStopped();
            if (!(await delete(items[i])).Success)
                failed.Add(items[i].Name);
        }
        return failed;
    }
}
