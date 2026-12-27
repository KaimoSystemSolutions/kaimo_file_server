using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services.ShareLinks;

namespace Kaimo_File_Server.Web.Components.Pages.PublicShare;

/// <summary>
/// Selected files whose name is taken: the visitor decides once for all of them. The page never tells
/// which files these are, because the content of the folder is none of the visitor's business.
/// </summary>
public partial class PublicShareLink
{
    // Set while the question is shown.
    private TaskCompletionSource<FileBrowserViewModel.UploadConflictAction>? _conflictChoice;

    /// <summary>The taken names of one selection (position → existing file) and what to do with them.</summary>
    private sealed class ExistingFiles(
        IReadOnlyDictionary<int, string> paths, FileBrowserViewModel.UploadConflictAction action)
    {
        private readonly HashSet<string> _overwritten = [];

        public bool SkipsAny => paths.Count > 0 && action == FileBrowserViewModel.UploadConflictAction.Discard;

        public bool Skips(int index) => SkipsAny && paths.ContainsKey(index);

        /// <summary>True once per existing file: two selected files of one name must not replace each other.</summary>
        public bool Overwrites(int index)
            => action == FileBrowserViewModel.UploadConflictAction.Overwrite
               && paths.TryGetValue(index, out var path) && _overwritten.Add(path);
    }

    private async Task<ExistingFiles> ResolveExistingAsync(IReadOnlyList<(string Name, string Dir)> files, CancellationToken ct)
    {
        var paths = await Uploads.FindExistingAsync(_link!, files, _visitor.Folder);
        // A name taken only after this check is stored as "name (2).ext", like without a question.
        if (paths.Count == 0) return new(paths, FileBrowserViewModel.UploadConflictAction.Rename);

        _conflictChoice = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StateHasChanged();
        try
        {
            return new(paths, await _conflictChoice.Task.WaitAsync(ct));
        }
        catch (OperationCanceledException)
        {
            // The page was closed; the batch loop marks every file as cancelled.
            return new(paths, FileBrowserViewModel.UploadConflictAction.Rename);
        }
        finally
        {
            _conflictChoice = null;
        }
    }

    private void ChooseForExisting(FileBrowserViewModel.UploadConflictAction action) => _conflictChoice?.TrySetResult(action);

    // When existing files are left out, uploaded and skipped files look alike.
    private static void SetFinished(UploadItem item)
    {
        item.Tone = "done";
        item.StateText = T("Web_PublicUpload_Finished", "Finished");
    }
}
