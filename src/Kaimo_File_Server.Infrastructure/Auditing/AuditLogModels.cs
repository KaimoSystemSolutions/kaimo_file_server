using Kaimo_File_Server.Core.Domain.Auditing;

namespace Kaimo_File_Server.Infrastructure.Auditing;

/// <summary>
/// Filter of the audit log; unset values do not filter. <paramref name="ToUtc"/> is exclusive,
/// <paramref name="Actor"/> and <paramref name="Target"/> match a part of the name in any case; the
/// target of a moved file is also found by its new place.
/// </summary>
public sealed record AuditLogQuery(
    DateTime? FromUtc = null,
    DateTime? ToUtc = null,
    string? Actor = null,
    string? Target = null,
    AuditAction? Action = null,
    AuditTargetType? TargetType = null);

/// <summary>
/// Position in the newest-first order. Paging continues behind the last entry seen instead of
/// skipping a number of rows, so entries that arrive meanwhile do not shift the pages.
/// </summary>
public sealed record AuditCursor(DateTime AtUtc, long Id)
{
    public static AuditCursor After(AuditEntry entry) => new(entry.AtUtc, entry.Id);
}
