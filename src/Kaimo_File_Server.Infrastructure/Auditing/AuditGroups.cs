using Kaimo_File_Server.Core.Domain.Auditing;

namespace Kaimo_File_Server.Infrastructure.Auditing;

/// <summary>
/// One row of the audit list: a single entry, or a series of file operations that belong together.
/// </summary>
/// <param name="TargetName">The object, or the folder all objects of the series lie in.</param>
/// <param name="NewName">Where it went, if it did; for other single entries the new value.</param>
/// <param name="Objects">Number of different files and folders.</param>
/// <param name="Entries">The entries behind the row, newest first.</param>
public sealed record AuditGroup(
    AuditAction Action, string TargetName, string? NewName, int Objects, bool HasFolders, IReadOnlyList<AuditEntry> Entries)
{
    public AuditEntry Newest => Entries[0];

    /// <summary>The row says something else than its entry, so the entries are worth showing.</summary>
    public bool IsSeries => Entries.Count > 1 || Action != Newest.Action;
}

/// <summary>A page of <see cref="AuditGroup"/>; <paramref name="Next"/> is null on the last one.</summary>
public sealed record AuditGroupPage(IReadOnlyList<AuditGroup> Groups, AuditCursor? Next);
