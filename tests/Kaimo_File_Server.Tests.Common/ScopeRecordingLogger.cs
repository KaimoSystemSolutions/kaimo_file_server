using Kaimo_File_Server.Core.Logging;
using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Tests.Common;

/// <summary>
/// Test logger that remembers its open scopes, so a test can assert which
/// <see cref="LogCorrelation"/> was active when a message was written or a
/// collaborator ran. Scopes are tracked per async flow, like the real scope provider.
/// </summary>
public sealed class ScopeRecordingLogger<T> : ILogger<T>
{
    private readonly AsyncLocal<ScopeNode?> _current = new();

    public List<(LogLevel Level, string Message, LogCorrelation? Correlation)> Entries { get; } = [];

    /// <summary>The innermost correlation open in the calling async flow, or null.</summary>
    public LogCorrelation? CurrentCorrelation
    {
        get
        {
            for (var node = _current.Value; node is not null; node = node.Parent)
                if (node.State is LogCorrelation correlation)
                    return correlation;
            return null;
        }
    }

    public IDisposable BeginScope<TState>(TState state) where TState : notnull
    {
        var node = new ScopeNode(state, _current.Value);
        _current.Value = node;
        return new Pop(this, node);
    }

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (Entries)
            Entries.Add((logLevel, formatter(state, exception), CurrentCorrelation));
    }

    private sealed record ScopeNode(object State, ScopeNode? Parent);

    private sealed class Pop(ScopeRecordingLogger<T> owner, ScopeNode node) : IDisposable
    {
        public void Dispose()
        {
            if (owner._current.Value == node)
                owner._current.Value = node.Parent;
        }
    }
}
