using System.Globalization;
using Kaimo_File_Server.Core.Logging;
using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Infrastructure.Logging;

/// <summary>
/// Area and background filter on the raw archive line. Most lines are framework or polling noise,
/// so they are dropped by looking at level, category and event id near the start of the line,
/// without parsing the JSON. A line it cannot read is kept and decided by the full match.
/// </summary>
/// <remarks>One instance per query (not thread-safe): it remembers the area of each category.</remarks>
internal sealed class LineOriginFilter
{
    // Quotes inside values are escaped on disk, so these can only match real property names,
    // and the entry's own properties are written before message, properties and scopes.
    private const string CategoryToken = "\"category\":\"";
    private const string EventIdToken = "\"eventId\":";
    private const string InformationToken = "\"level\":\"Information\"";

    private readonly IReadOnlyCollection<LogArea>? _areas;
    private readonly bool _includeBackground;
    private readonly Dictionary<string, bool> _isAreaWanted = new(StringComparer.Ordinal);

    private LineOriginFilter(IReadOnlyCollection<LogArea>? areas, bool includeBackground)
    {
        _areas = areas;
        _includeBackground = includeBackground;
    }

    /// <summary>The filter for a query, or null when it selects every area and background.</summary>
    public static LineOriginFilter? For(LogArchiveQuery query)
    {
        var areas = query.Areas is { Count: > 0 } ? query.Areas : null;
        return areas is null && query.IncludeBackground ? null : new LineOriginFilter(areas, query.IncludeBackground);
    }

    public bool CanSkip(string line)
    {
        var start = line.IndexOf(CategoryToken, StringComparison.Ordinal);
        if (start < 0)
            return false;
        start += CategoryToken.Length;
        var length = line.AsSpan(start).IndexOf('"');
        if (length < 0)
            return false;

        var category = line.AsSpan(start, length);
        if (_areas is not null)
        {
            var lookup = _isAreaWanted.GetAlternateLookup<ReadOnlySpan<char>>();
            if (!lookup.TryGetValue(category, out var wanted))
                lookup[category] = wanted = _areas.Contains(LogClassifier.AreaOf(category.ToString()));
            if (!wanted)
                return true;
        }

        return !_includeBackground
               && line.AsSpan(0, start).Contains(InformationToken, StringComparison.Ordinal)
               && TryReadEventId(line.AsSpan(start + length), out var eventId)
               && LogClassifier.IsBackground(LogLevel.Information, category, eventId);
    }

    private static bool TryReadEventId(ReadOnlySpan<char> rest, out int eventId)
    {
        eventId = 0;
        var start = rest.IndexOf(EventIdToken, StringComparison.Ordinal);
        if (start < 0)
            return false;
        rest = rest[(start + EventIdToken.Length)..];
        var end = rest.IndexOfAnyExceptInRange('0', '9');
        return int.TryParse(end < 0 ? rest : rest[..end], NumberStyles.None, CultureInfo.InvariantCulture, out eventId);
    }
}
