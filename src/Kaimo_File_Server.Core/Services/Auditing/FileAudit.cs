using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Helpers;

namespace Kaimo_File_Server.Core.Services.Auditing;

/// <summary>
/// Records what happens to the files and folders of one share, one entry per operation. Entries
/// go through the queue of <see cref="IAuditLog"/>, so a file operation never waits for them.
/// </summary>
public sealed class FileAudit
{
    private readonly IAuditLog _log;
    private readonly Guid _shareId;
    private readonly string _shareName;
    // Null = no recycle bin, whatever a folder is called.
    private readonly int? _recycleRootDepth;

    public FileAudit(IAuditLog log, ShareDefinition share)
        => (_log, _shareId, _shareName, _recycleRootDepth) = (log, share.Id, share.Name, share.RecycleRootDepth);

    /// <summary>
    /// For remote storage. Paths are relative to the virtual share, also when it is reached through
    /// the folder it is mounted as, so one file has one name in the log.
    /// </summary>
    public FileAudit(IAuditLog log, CloudAccessShare share)
        => (_log, _shareId, _shareName) = (log, share.Id, share.Name);

    /// <param name="path">Share-relative path of the object.</param>
    /// <param name="user">Whose rights were used; recorded when no <see cref="AuditActor"/> is set.</param>
    public void Record(AuditAction action, string path, bool isDirectory, UserContext? user = null)
        => Write(action, NameOf(path, isDirectory), after: null, user);

    public void RecordExtraction(string archivePath, string folderPath, UserContext? user = null, bool isPartial = false)
        => Write(isPartial ? AuditAction.ArchiveExtractedPartly : AuditAction.ArchiveExtracted,
            NameOf(archivePath, isDirectory: false), NameOf(folderPath, isDirectory: true), user);

    private void Write(AuditAction action, string target, string? after, UserContext? user)
    {
        var actor = AuditActor.Current;
        _log.Record(new AuditEntry
        {
            ActorUserId = actor is null ? user?.User.Id : actor.UserId,
            ActorName = actor is null ? user?.User.Username : actor.UserName,
            Channel = actor?.Channel,
            CorrelationId = actor?.CorrelationId,
            Action = action,
            TargetType = AuditTargetType.FileOrFolder,
            TargetId = _shareId.ToString(),
            TargetName = target,
            After = after,
        });
    }

    /// <summary>A rename on disk, which is also how the recycle bin works.</summary>
    public void RecordMove(string oldPath, string newPath, bool isDirectory, UserContext? user = null)
    {
        var wasInBin = _recycleRootDepth is { } depth && ShareEntryPolicy.IsRecycleBinPath(oldPath, depth);
        var isInBin = _recycleRootDepth is { } newDepth && ShareEntryPolicy.IsRecycleBinPath(newPath, newDepth);
        var action = wasInBin != isInBin ? isInBin ? AuditAction.Recycled : AuditAction.RestoredFromRecycleBin
            : ShareRelativePath.GetParent(oldPath) == ShareRelativePath.GetParent(newPath) ? AuditAction.Renamed
            : AuditAction.Moved;
        Write(action, NameOf(oldPath, isDirectory), NameOf(newPath, isDirectory), user);
    }

    private string NameOf(string path, bool isDirectory)
        => (path.Length == 0 ? _shareName : $"{_shareName}/{path}") + (isDirectory ? "/" : "");
}
