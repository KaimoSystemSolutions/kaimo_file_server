using Kaimo_File_Server.Core.Domain.Auditing;

namespace Kaimo_File_Server.Core.Services.Auditing;

/// <summary>
/// Records who did what. <see cref="Record"/> only puts the entry into a queue: it neither waits
/// for the database nor throws, so the audited operation cannot be slowed down or fail because of it.
/// </summary>
public interface IAuditLog
{
    void Record(AuditEntry entry);
}
