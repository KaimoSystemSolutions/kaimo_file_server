using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Security;

namespace Kaimo_File_Server.Infrastructure.Auditing;

/// <summary>Who did it, how and in which share. Only entries that agree in all of it can belong together.</summary>
internal readonly record struct AuditScope(Guid? UserId, string? UserName, SecurityChannel? Channel, Guid? Run, string? ShareId)
{
    public static AuditScope Of(AuditEntry e) => new(e.ActorUserId, e.ActorName, e.Channel, e.CorrelationId, e.TargetId);
}

/// <summary>
/// Recognizes the steps of one save, fed from the oldest entry to the newest. Programs write a
/// temporary file and swap it with the document; <c>RecentVersionRenames</c> keeps the versions of
/// a document together across the same steps.
/// </summary>
internal sealed class AuditOperations
{
    /// <summary>One thing a user did: a single entry, or the steps of one save.</summary>
    internal sealed class Operation(AuditEntry first)
    {
        public List<AuditEntry> Entries { get; } = [first];
        public DateTime StartedAt { get; set; } = first.AtUtc;
        public DateTime EndedAt => Entries[^1].AtUtc;
        public AuditAction Action { get; private set; } = first.Action;
        public string Target { get; private set; } = first.TargetName;
        public string? NewName { get; private set; } = first.After;

        /// <summary>Name whose content was just moved away; what appears there next is its new content.</summary>
        public string? Vacated { get; set; }

        /// <summary>Name the previous content was moved to; its removal belongs to the save.</summary>
        public string? Aside { get; set; }

        public void Become(AuditAction action, string target)
            => (Action, Target, NewName, Vacated) = (action, target, null, null);

        /// <summary>Whether it wrote the file or created the folder <paramref name="name"/>.</summary>
        public bool Wrote(string name) => Target == name && Action is (AuditAction.Created or AuditAction.Changed);
    }

    private readonly List<Operation> _all = [];
    // The latest operation that touched a name, as its place or as the place something went to.
    private readonly Dictionary<(AuditScope, string), Operation> _latest = [];

    /// <summary>In the order of their first entries; one that became part of another is left out.</summary>
    public IEnumerable<Operation> All => _all.Where(o => o.Entries.Count > 0);

    public void Add(AuditEntry entry)
    {
        if (!AuditGrouping.IsFileOperation(entry))
        {
            _all.Add(new Operation(entry));
            return;
        }

        var operation = entry.Action switch
        {
            AuditAction.Created or AuditAction.Changed => JoinWrite(entry),
            AuditAction.Renamed when entry.After is { } newName => JoinRename(entry, newName),
            AuditAction.Recycled or AuditAction.Deleted => JoinRemoval(entry),
            _ => null,
        };
        if (operation is null)
            _all.Add(operation = Start(entry));
        else
            operation.Entries.Add(entry);

        var scope = AuditScope.Of(entry);
        _latest[(scope, entry.TargetName)] = operation;
        if (entry.After is { } after)
            _latest[(scope, after)] = operation;
    }

    private static Operation Start(AuditEntry entry)
    {
        var operation = new Operation(entry);
        if (entry is not { Action: AuditAction.Renamed, After: { } newName } || newName.EndsWith('/'))
            return operation;
        if (IsTemporary(entry.TargetName) && !IsTemporary(newName))
            operation.Become(AuditAction.Changed, newName);
        else
            (operation.Vacated, operation.Aside) = (entry.TargetName, newName);
        return operation;
    }

    private Operation? JoinWrite(AuditEntry entry)
    {
        var name = entry.TargetName;
        if (Recent(entry, name) is not { } operation)
            return null;
        if (operation.Vacated == name)
        {
            operation.Become(AuditAction.Changed, name);
            return operation;
        }
        return entry.Action == AuditAction.Changed && operation.Wrote(name) ? operation : null;
    }

    private Operation? JoinRename(AuditEntry entry, string newName)
    {
        var name = entry.TargetName;
        var written = Recent(entry, name) is { } source && source.Wrote(name) ? source : null;
        if (Recent(entry, newName) is { } moved && moved.Vacated == newName)
        {
            moved.Become(AuditAction.Changed, newName);
            if (written is not null)
            {
                moved.StartedAt = moved.StartedAt < written.StartedAt ? moved.StartedAt : written.StartedAt;
                moved.Entries.AddRange(written.Entries);
                written.Entries.Clear();
            }
            return moved;
        }
        // A document that becomes a temporary file is moved aside, which starts a save of its own.
        if (written is null || IsTemporary(newName) || written.Action != AuditAction.Created && !IsTemporary(name))
            return null;
        // "New folder" or a finished download only gets its name now; a temporary file replaces a document.
        written.Become(IsTemporary(name) ? AuditAction.Changed : AuditAction.Created, newName);
        return written;
    }

    private Operation? JoinRemoval(AuditEntry entry)
        => Recent(entry, entry.TargetName) is { Action: AuditAction.Changed } operation && operation.Aside == entry.TargetName ? operation : null;

    private Operation? Recent(AuditEntry entry, string name)
        => _latest.TryGetValue((AuditScope.Of(entry), name), out var operation) && operation.Entries.Count > 0
           && entry.AtUtc - operation.StartedAt <= AuditGrouping.SaveWindow ? operation : null;

    private static bool IsTemporary(string name) => name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
}
