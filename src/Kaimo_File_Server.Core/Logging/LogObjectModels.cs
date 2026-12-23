namespace Kaimo_File_Server.Core.Logging;

/// <summary>An object log lines can belong to; <paramref name="Type"/> is a <see cref="LogCorrelation"/> key.</summary>
/// <param name="Hint">Tells apart objects of the same name, e.g. the local folder of a sync.</param>
public sealed record LogObjectRef(string Type, Guid Id, string Name, string? Hint = null);

/// <summary>One run found in the log archive.</summary>
/// <param name="Target">The sync or backup job that ran, when it is not the object asked for.</param>
public sealed record LogRunRef(string Id, DateTimeOffset StartedUtc, string? Operation, string? Target);
