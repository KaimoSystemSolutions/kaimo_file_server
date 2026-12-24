using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Services.Auditing;
using Kaimo_File_Server.Core.Storage;

namespace Kaimo_File_Server.Web.Components.ViewModels;

/// <summary>The writes several operations share, each with its entry in the audit log.</summary>
public sealed partial class RemoteCloudAccessFileBrowserViewModel
{
    // Paths of the items in the folders written to, since the listing on screen was loaded. Every write
    // drops the cached listings, so without it an upload would list its folder again for every file.
    private readonly Dictionary<(Guid ShareId, string Folder), HashSet<string>> _knownItems = [];

    private FileAudit? AuditOf(RemoteTarget target) => _auditLog is null ? null : new FileAudit(_auditLog, target.Share);

    private async Task CreateDirectoryAsync(RemoteTarget target, string path, CancellationToken cancellationToken = default)
    {
        var known = _auditLog is null ? null : await KnownItemsAsync(target, ShareRelativePath.GetParent(path));
        await target.Files.CreateDirectoryAsync(RemotePath(target.Share, path), cancellationToken);
        if (known?.Add(path) == true)   // some providers accept a folder that is already there
            AuditOf(target)?.Record(AuditAction.Created, path, isDirectory: true, target.Actor);
    }

    private async Task DeleteItemAsync(RemoteTarget target, FileMetadata item)
    {
        var path = ShareRelativeOf(item);
        try
        {
            await target.Files.DeleteAsync(RemotePath(target.Share, path), item.IsDirectory);
        }
        catch (Exception exception) when (PartialChange.IsMarked(exception))
        {
            AuditOf(target)?.Record(AuditAction.DeletedPartly, path, item.IsDirectory, target.Actor);
            throw;
        }
        AuditOf(target)?.Record(AuditAction.Deleted, path, item.IsDirectory, target.Actor);
    }

    private async Task MoveItemAsync(RemoteTarget target, FileMetadata item, string newPath)
    {
        var path = ShareRelativeOf(item);
        await target.Files.MoveAsync(RemotePath(target.Share, path), RemotePath(target.Share, newPath));
        AuditOf(target)?.RecordMove(path, ShareRelativePath.Normalize(newPath), item.IsDirectory, target.Actor);
    }

    private async Task UploadAsync(RemoteTarget target, string path, Stream content, CancellationToken cancellationToken)
    {
        var known = _auditLog is null ? null : await KnownItemsAsync(target, ShareRelativePath.GetParent(path));
        await target.Files.WriteAsync(RemotePath(target.Share, path), content, overwrite: true, cancellationToken);
        if (known is not null)
            AuditOf(target)?.Record(known.Add(path) ? AuditAction.Created : AuditAction.Changed, path, isDirectory: false, target.Actor);
    }

    /// <summary>Only tells new items from existing ones: if the folder cannot be listed, its items count as new.</summary>
    private async Task<HashSet<string>> KnownItemsAsync(RemoteTarget target, string folder)
    {
        if (_knownItems.TryGetValue((target.Share.Id, folder), out var known)) return known;
        try
        {
            known = (await ListCoreAsync(target, folder)).Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        return _knownItems[(target.Share.Id, folder)] = known;
    }
}
