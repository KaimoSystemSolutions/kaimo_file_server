using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Core.Logging;

public static class LogArchiveQueryLimits
{
    public const int MaxExcludedMessagePrefixes = 5;
    public const int MaxExcludedMessagePrefixLength = 200;
}

/// <summary>A structured entry persisted as one line in the log archive.</summary>
public sealed class LogArchiveEntry
{
    public DateTimeOffset TimestampUtc { get; init; }
    public long Sequence { get; init; }
    public LogLevel Level { get; init; }
    public string Service { get; init; } = "";
    public string Instance { get; init; } = "";
    public string Category { get; init; } = "";
    public int EventId { get; init; }
    public string? EventName { get; init; }
    public string Message { get; init; } = "";
    public string? Exception { get; init; }
    public string? TraceId { get; init; }
    public string? SpanId { get; init; }
    public IReadOnlyDictionary<string, string?>? Properties { get; init; }
    public IReadOnlyList<string>? Scopes { get; init; }
    /// <summary>Object and run the entry belongs to (see <see cref="LogCorrelation"/>); null for
    /// entries written outside a correlation scope and for entries from before it existed.</summary>
    public IReadOnlyDictionary<string, string>? Context { get; init; }
}

/// <summary>Server-side filters for archive queries and downloads.</summary>
/// <remarks>
/// When <paramref name="Levels"/> is provided it is an explicit allow-list (an
/// empty set matches nothing); otherwise <paramref name="MinimumLevel"/> applies
/// as a lower bound. This keeps existing minimum-level callers working while the
/// viewer selects individual levels. <paramref name="UtcDate"/> is the first and
/// <paramref name="UtcDateTo"/> the last day (inclusive) of the selected range, as days in
/// the <paramref name="DateZoneId"/> zone when one is given (archive folders stay per UTC
/// day). Only <paramref name="UtcDate"/> set = that single day; only
/// <paramref name="UtcDateTo"/> set = everything up to that day; neither = all days.
/// <paramref name="Context"/> keeps only entries whose context holds every given key with that
/// value (case-insensitive), e.g. one sync or one run (keys from <see cref="LogCorrelation"/>).
/// <paramref name="Areas"/> keeps only those areas (null or empty = all), and
/// <paramref name="IncludeBackground"/> = false leaves out background lines; both are derived by
/// <see cref="LogClassifier"/>. <paramref name="EventIds"/> keeps only those events (null or empty = all).
/// <paramref name="OrderByTime"/> writes a download in time order across all sources instead of
/// source by source; query results are always newest first.
/// </remarks>
public sealed record LogArchiveQuery(
    IReadOnlyCollection<string> Sources,
    LogLevel MinimumLevel = LogLevel.Information,
    string? SearchText = null,
    int Limit = 1000,
    DateOnly? UtcDate = null,
    IReadOnlyCollection<string>? ExcludedMessagePrefixes = null,
    IReadOnlyCollection<LogLevel>? Levels = null,
    string? DateZoneId = null,
    DateOnly? UtcDateTo = null,
    IReadOnlyDictionary<string, string>? Context = null,
    IReadOnlyCollection<LogArea>? Areas = null,
    bool IncludeBackground = true,
    IReadOnlyCollection<int>? EventIds = null,
    bool OrderByTime = false)
{
    /// <summary>The selected first and last day (inclusive, either may be open); a
    /// reversed range is put in order.</summary>
    public (DateOnly? First, DateOnly? Last) DayRange
    {
        get
        {
            var first = UtcDate;
            var last = UtcDateTo ?? UtcDate;
            return first is { } f && last is { } l && l < f ? (l, f) : (first, last);
        }
    }

    /// <summary>Whether a timestamp falls within the selected day range, in the
    /// <see cref="DateZoneId"/> zone (the viewer's) when set and known, else in UTC.</summary>
    public bool IsOnSelectedDay(DateTimeOffset timestamp)
    {
        var (first, last) = DayRange;
        if (first is null && last is null)
            return true;
        var zone = DateZoneId is { Length: > 0 } id && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var found)
            ? found
            : TimeZoneInfo.Utc;
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timestamp, zone).DateTime);
        return (first is null || day >= first) && (last is null || day <= last);
    }
}

public sealed record LogArchiveQueryResult(
    IReadOnlyList<LogArchiveEntry> Entries,
    bool HasMore);

public interface ILogArchiveReader
{
    Task<IReadOnlyList<string>> GetSourcesAsync(CancellationToken cancellationToken = default);

    Task<LogArchiveQueryResult> QueryAsync(
        LogArchiveQuery query,
        CancellationToken cancellationToken = default);

    Task WriteDownloadAsync(
        LogArchiveQuery query,
        Stream destination,
        bool readable = false,
        CancellationToken cancellationToken = default);
}
