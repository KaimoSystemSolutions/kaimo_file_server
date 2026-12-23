using Kaimo_File_Server.Core.Security;

namespace Kaimo_File_Server.Core.Services.Auditing;

/// <summary>
/// Who is behind the code that is running: set once where a request, a UI event or a run starts,
/// and read where a change is recorded. It follows the asynchronous flow, also into work started
/// from there with <c>Task.Run</c>. No actor means that the server itself acts.
/// </summary>
public sealed record AuditActor(Guid? UserId, string? UserName, SecurityChannel? Channel, Guid? CorrelationId = null)
{
    private static readonly AsyncLocal<AuditActor?> Ambient = new();

    public static AuditActor? Current => Ambient.Value;

    /// <summary>
    /// Makes <paramref name="actor"/> the current one until the result is disposed; null for work
    /// the server does by itself inside a user's request, such as renewing a token.
    /// </summary>
    public static IDisposable Use(AuditActor? actor)
    {
        var previous = Ambient.Value;
        Ambient.Value = actor;
        return new Restore(previous);
    }

    private sealed class Restore(AuditActor? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}
