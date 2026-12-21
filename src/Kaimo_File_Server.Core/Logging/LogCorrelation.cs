namespace Kaimo_File_Server.Core.Logging;

/// <summary>
/// Log scope state that tags every entry written inside it with the object it belongs to
/// (sync, storage connection, backup job, backup repository) and the run of that object.
/// Open it once at the start of a run with <c>logger.BeginScope(correlation)</c>; the log
/// archive stores the values as the entry's context, so one object or one run can be found
/// across all sources. Never open it per file or item: it is meant for run boundaries.
/// </summary>
/// <remarks>
/// Keys are the object type (value = id in "D" format), <c>&lt;type&gt;.name</c> (the display
/// name at the time of the run), <see cref="Run"/> and <see cref="Operation"/>. Instances are
/// immutable; <see cref="And"/> and <see cref="WithRun"/> return new ones.
/// </remarks>
public sealed class LogCorrelation
{
    public const string Sync = "sync";
    public const string Connection = "connection";
    public const string BackupJob = "backup-job";
    public const string BackupRepository = "backup-repo";
    public const string Run = "run";
    public const string Operation = "operation";

    private readonly Dictionary<string, string> _values;

    private LogCorrelation(Dictionary<string, string> values) => _values = values;

    /// <summary>The key/value pairs written to the entry's context.</summary>
    public IReadOnlyDictionary<string, string> Values => _values;

    /// <summary>The key holding the display name of an object type.</summary>
    public static string NameKey(string objectType) => objectType + ".name";

    /// <summary>The canonical text form of an id in the context.</summary>
    public static string Format(Guid id) => id.ToString("D");

    public static LogCorrelation For(string objectType, Guid id, string? name = null)
        => new LogCorrelation(new Dictionary<string, string>(StringComparer.Ordinal)).And(objectType, id, name);

    /// <summary>Adds a further object, e.g. the connection a sync runs over.</summary>
    public LogCorrelation And(string objectType, Guid id, string? name = null)
    {
        var values = new Dictionary<string, string>(_values, StringComparer.Ordinal) { [objectType] = Format(id) };
        if (!string.IsNullOrWhiteSpace(name))
            values[NameKey(objectType)] = name.Trim();
        return new LogCorrelation(values);
    }

    /// <summary>Adds the id of one execution and, optionally, what kind of operation it is.</summary>
    public LogCorrelation WithRun(Guid runId, string? operation = null)
    {
        var values = new Dictionary<string, string>(_values, StringComparer.Ordinal) { [Run] = Format(runId) };
        if (!string.IsNullOrWhiteSpace(operation))
            values[Operation] = operation.Trim();
        return new LogCorrelation(values);
    }

    public override string ToString() => string.Join(' ', _values.Select(pair => $"{pair.Key}={pair.Value}"));
}
