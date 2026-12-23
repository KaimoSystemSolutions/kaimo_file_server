using Kaimo_File_Server.Infrastructure.Auditing;

namespace Kaimo_File_Server.Web.Services.Downloads;

/// <summary>
/// A one-time capability token for exporting the audit log: the filter that was on screen, the
/// Global admin it was issued to and the file format. The controller re-checks that user.
/// </summary>
public sealed record AuditDownloadTicket(AuditLogQuery Query, Guid UserId, AuditExportFormat Format);

/// <summary>Short-lived, single-use ticket store for audit exports (see <see cref="OneTimeTicketStore{TTicket}"/>).</summary>
public sealed class AuditDownloadTicketStore() : OneTimeTicketStore<AuditDownloadTicket>(TimeSpan.FromMinutes(5));
