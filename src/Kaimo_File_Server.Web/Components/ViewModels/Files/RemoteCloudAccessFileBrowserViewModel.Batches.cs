using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Services.ExternalStorage;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>
/// Batches (delete, paste, drag of several items) pinned to the virtual share they started in.
/// A load swaps connection and share before the new listing arrives, so a batch confirmed
/// meanwhile, or still running, must not resolve its paths against the browser's current state.
/// </summary>
public sealed partial class RemoteCloudAccessFileBrowserViewModel
{
    // The connection, share, write permission and user of a loaded listing. Opening a share on another
    // connection disposes the old session: a batch pinned to it then fails its remaining items
    // instead of acting on the newly opened share.
    private sealed record RemoteTarget(IRemoteFileStore Files, CloudAccessShare Share, bool Writable, UserContext Actor)
        : FileOperationTarget;

    // The share whose listing is on screen, set when a load completes and kept while the next
    // one runs, so a batch confirmed meanwhile acts on the items the user sees.
    private RemoteTarget? _shownTarget;

    public override FileOperationTarget? CaptureOperationTarget() => _shownTarget;

    public override async Task CreateFolderAtAsync(string path, FileOperationTarget? target)
    {
        var result = await RunWriteAsync(target,
            pin => CreateDirectoryAsync(pin, ShareRelativePath.Normalize(path)),
            R("Web_CloudAccess_Error_CreateFolder"));
        if (!result.Success) throw new IOException(result.Error);
    }

    public override Task<OperationResult> DeleteAsync(FileMetadata item, FileOperationTarget? target)
        => RunWriteAsync(target, pin => DeleteItemAsync(pin, item), R("Web_CloudAccess_Error_Delete"));

    public override Task<OperationResult> MoveAsync(
        FileMetadata item, string destinationPath, FileOperationTarget? target)
        => RunWriteAsync(target, pin => MoveItemAsync(pin, item, ShareRelativePath.Combine(destinationPath, item.Name)),
            R("Web_CloudAccess_Error_Move"));

    public override Task<List<FileMetadata>> ListDirectoryAsync(string directoryPath, FileOperationTarget? target)
        => ListCoreAsync(target, ShareRelativeOf(new FileMetadata { Path = directoryPath }));

    public override async Task CopyAsync(
        FileMetadata item, string targetPath, CancellationToken cancellationToken, FileOperationTarget? target)
    {
        var result = await RunWriteAsync(target, pin => CopyRemoteItemAsync(pin,
                RemotePath(pin.Share, ShareRelativeOf(item)), ShareRelativePath.Normalize(targetPath),
                item.IsDirectory, cancellationToken),
            R("Web_CloudAccess_Error_RemoteCopy"));
        if (!result.Success) throw new IOException(result.Error);
    }
}
