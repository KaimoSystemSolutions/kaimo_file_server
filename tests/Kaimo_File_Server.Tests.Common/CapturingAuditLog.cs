using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Services.Auditing;

namespace Kaimo_File_Server.Tests.Common;

/// <summary>Keeps what was recorded in the audit log.</summary>
public sealed class CapturingAuditLog : IAuditLog
{
    public List<AuditEntry> Entries { get; } = [];

    public void Record(AuditEntry entry) => Entries.Add(entry);

    /// <summary>"Action target -> new target" of every entry, in the order of recording.</summary>
    public string[] Lines
        => Entries.Select(e => $"{e.Action} {e.TargetName}{(e.After is null ? "" : $" -> {e.After}")}").ToArray();
}
