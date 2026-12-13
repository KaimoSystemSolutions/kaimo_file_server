using System.Globalization;
using System.Text.RegularExpressions;
using Kaimo_File_Server.Core.Services.ExternalStorage;

namespace Kaimo_File_Server.Infrastructure.ExternalStorage.Ssh;

/// <summary>
/// Turns the stdout of <c>rsync --itemize-changes --info=progress2 --no-human-readable</c> into
/// <see cref="OptimizedSyncProgress"/> snapshots, one line at a time. Lines it does not recognise
/// change nothing: a progress display must never fail a transfer.
/// </summary>
/// <remarks>
/// A progress2 line reads <c>BYTES PCT% RATE TIME [(xfr#N, ir-chk|to-chk=LEFT/TOTAL)]</c>; rsync 3.5
/// writes BYTES with a trailing <c>B</c>, older versions without. rsync's
/// own percentage only counts bytes against the size found so far, so a converged tree sits at 0%
/// and incremental recursion makes it jump back. The reported percentage is therefore the larger
/// of bytes and checked entries, held monotonic and below 100 until the process has exited. In an
/// incremental run it only moves once the total is final (to-chk).
/// </remarks>
internal sealed partial class RsyncProgressTracker
{
    private long _bytes;
    private int _bytePercent;
    private long _bytesPerSecond;
    private int _percent;
    private int _filesTransferred;
    private int _itemsChecked;
    private int? _itemsTotal;
    private bool _totalIsFinal;
    private bool _incremental;
    private string? _currentPath;

    /// <summary>Returns the new snapshot when the line changed it, otherwise null.</summary>
    public OptimizedSyncProgress? Accept(string line)
    {
        // "receiving/sending incremental file list": the tree is discovered while it transfers.
        if (line.EndsWith("incremental file list", StringComparison.Ordinal))
        {
            _incremental = true;
            return null;
        }

        // Itemized transfer: "<f" (sent) or ">f" (received), eleven flag characters, a space, the path.
        if (line.Length > 12 && line[1] == 'f' && line[0] is '<' or '>' && line[11] == ' ')
        {
            _currentPath = RsyncProcessRunner.UnescapeName(line[12..]);
            return Snapshot();
        }

        Match match = ProgressLine().Match(line);
        if (!match.Success
            || !long.TryParse(match.Groups["bytes"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out long bytes)
            || !int.TryParse(match.Groups["pct"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int rawPercent)
            || !double.TryParse(match.Groups["rate"].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double rate))
            return null;

        if (match.Groups["xfr"].Success)
        {
            if (!int.TryParse(match.Groups["xfr"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int transferred)
                || !int.TryParse(match.Groups["left"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int left)
                || !int.TryParse(match.Groups["total"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int total)
                || left > total)
                return null;
            _filesTransferred = transferred;
            _itemsChecked = total - left;
            _itemsTotal = total;
            _totalIsFinal = match.Groups["kind"].ValueSpan is "to";
            _incremental |= !_totalIsFinal;
        }

        _bytes = bytes;
        _bytePercent = Math.Min(rawPercent, 100);
        _bytesPerSecond = (long)(rate * UnitFactor(match.Groups["unit"].ValueSpan));
        // While an incremental run is still discovering entries, bytes and entries are both measured
        // against a partial tree: the first small directory would latch the bar near the end. Hold it
        // until the total is final; the detail text still shows "checked x of ~y" meanwhile.
        if (!_incremental || _totalIsFinal)
        {
            int checkedPercent = _itemsTotal is > 0 ? (int)(_itemsChecked * 100L / _itemsTotal.Value) : 0;
            _percent = Math.Max(_percent, Math.Min(99, Math.Max(_bytePercent, checkedPercent)));
        }
        return Snapshot();
    }

    private OptimizedSyncProgress Snapshot()
        => new(_bytes, _percent, _bytesPerSecond, EstimateRemaining(),
            _filesTransferred, _itemsChecked, _itemsTotal, _totalIsFinal, _currentPath);

    /// <summary>The bytes still to go (from rsync's byte percentage) at the current rate; only once the total is known.</summary>
    private TimeSpan? EstimateRemaining()
    {
        if (!_totalIsFinal || _bytesPerSecond <= 0 || _bytePercent is <= 0 or >= 100)
            return null;
        double seconds = _bytes * (100.0 - _bytePercent) / _bytePercent / _bytesPerSecond;
        // Under a second says nothing (small files may still follow); beyond about four months neither.
        return seconds is >= 1 and < 10_000_000 ? TimeSpan.FromSeconds(Math.Round(seconds)) : null;
    }

    // rsync divides by 1024 for each unit step.
    private static double UnitFactor(ReadOnlySpan<char> unit) => unit switch
    {
        "kB" => 1024d,
        "MB" => 1024d * 1024,
        "GB" => 1024d * 1024 * 1024,
        "TB" => 1024d * 1024 * 1024 * 1024,
        _ => 1d
    };

    [GeneratedRegex(
        @"^\s*(?<bytes>\d+)B?\s+(?<pct>\d{1,3})%\s+(?<rate>\d+(?:[.,]\d+)?)(?<unit>[kMGT]?B)/s\s+\S+"
        + @"(?:\s+\(xfr#(?<xfr>\d+), (?<kind>ir|to)-chk=(?<left>\d+)/(?<total>\d+)\))?\s*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex ProgressLine();
}
