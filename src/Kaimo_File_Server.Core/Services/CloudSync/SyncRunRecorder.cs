using System.Threading.Channels;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;
using Microsoft.Extensions.Logging;

namespace Kaimo_File_Server.Core.Services.CloudSync;

/// <summary>
/// Records what one sync run changed, without ever slowing it down. The engine calls the
/// recording methods from its (parallel) reconciliation; each one only bumps counters with
/// <see cref="Interlocked"/> and does a non-blocking <c>TryWrite</c> into a bounded channel.
/// A single background writer (see <c>SyncRunRecorder.Writer.cs</c>) drains the channel into
/// the database in batches. Past the cap detail rows are dropped
/// (<see cref="SyncRun.ItemsTruncated"/>); a slow database only delays the rows (at most the
/// cap are buffered) and a failing one drops the rest; counters stay exact. Unchanged items are never recorded. Create one per run.
/// </summary>
public sealed partial class SyncRunRecorder
{
    public const int DefaultItemCap = 20_000;

    /// <summary>Length of the path columns; a longer row is left out instead of failing its batch.</summary>
    public const int MaxPathLength = 2000;

    private readonly ISyncRunRepository _store;
    private readonly SyncRun _run;
    private readonly SyncManifest? _previousManifest;
    private readonly ILogger? _logger;
    private readonly int _itemCap;
    private readonly Channel<SyncRunItem> _channel;

    // Created, Changed, Deleted × ToLocal, ToRemote (index = action * 2 + direction).
    private readonly int[] _counts = new int[6];
    private long _bytesDownloaded;
    private long _bytesUploaded;
    private int _accepted;
    private int _truncated;
    private int _completed;

    private SyncRunStatus _status;
    private string? _errorCode;
    private SyncFailure[] _failures = [];
    private readonly Task _writer;

    /// <param name="run">The run row with the definition snapshot; inserted as running at once.</param>
    /// <param name="previousManifest">
    /// What the last run left on both sides, if known: after the run it tells how many
    /// items a deleted folder held, which pairs folder moves.
    /// </param>
    public SyncRunRecorder(
        ISyncRunRepository store,
        SyncRun run,
        SyncManifest? previousManifest = null,
        ILogger? logger = null,
        int itemCap = DefaultItemCap)
    {
        _store = store;
        _run = run;
        _previousManifest = previousManifest;
        _logger = logger;
        _itemCap = itemCap;
        // Only reserved rows (at most the cap) ever enter the channel, so this capacity bounds
        // the memory and a burst is never dropped while the writer pauses between batches.
        _channel = Channel.CreateBounded<SyncRunItem>(new BoundedChannelOptions(Math.Max(1, itemCap))
        {
            SingleReader = true,
            SingleWriter = false,
            // TryWrite never waits in this mode; it returns false when the channel is full.
            FullMode = BoundedChannelFullMode.Wait
        });
        run.Kind = SyncRunKind.Run;
        run.Status = SyncRunStatus.Running;
        _writer = Task.Run(WriteAsync);
    }

    public Guid RunId => _run.Id;

    /// <summary>The live counters (final once the run is completed), for the run's finish log line.</summary>
    public (int Created, int Changed, int Deleted, long BytesDownloaded, long BytesUploaded) Totals()
        => (Volatile.Read(ref _counts[0]) + Volatile.Read(ref _counts[1]),
            Volatile.Read(ref _counts[2]) + Volatile.Read(ref _counts[3]),
            Volatile.Read(ref _counts[4]) + Volatile.Read(ref _counts[5]),
            Interlocked.Read(ref _bytesDownloaded),
            Interlocked.Read(ref _bytesUploaded));

    /// <summary>A new file or folder was copied to <paramref name="direction"/>'s endpoint.</summary>
    public void Created(string path, bool isDirectory, SyncRunDirection direction, long? size, DateTime? modifiedUtc)
    {
        if (!Count(SyncRunAction.Created, direction, isDirectory ? 0 : size ?? 0)
            || Relative(path) is not { } relative || !TryReserve())
            return;
        Write(new SyncRunItem
        {
            Path = relative,
            IsDirectory = isDirectory,
            Action = SyncRunAction.Created,
            Direction = direction,
            SizeAfter = isDirectory ? null : size,
            ModifiedAfterUtc = modifiedUtc
        });
    }

    /// <summary>An existing file was overwritten with the newer copy from the other endpoint.</summary>
    public void Changed(string path, SyncRunDirection direction, long sizeBefore, DateTime modifiedBeforeUtc,
        long sizeAfter, DateTime modifiedAfterUtc)
    {
        if (!Count(SyncRunAction.Changed, direction, sizeAfter)
            || Relative(path) is not { } relative || !TryReserve())
            return;
        Write(new SyncRunItem
        {
            Path = relative,
            Action = SyncRunAction.Changed,
            Direction = direction,
            SizeBefore = sizeBefore,
            SizeAfter = sizeAfter,
            ModifiedBeforeUtc = modifiedBeforeUtc,
            ModifiedAfterUtc = modifiedAfterUtc
        });
    }

    /// <summary>A file or folder was removed on <paramref name="direction"/>'s endpoint.</summary>
    public void Deleted(string path, bool isDirectory, SyncRunDirection direction, long? size, DateTime? modifiedUtc)
    {
        if (!Count(SyncRunAction.Deleted, direction, 0)
            || Relative(path) is not { } relative || !TryReserve())
            return;
        Write(new SyncRunItem
        {
            Path = relative,
            IsDirectory = isDirectory,
            Action = SyncRunAction.Deleted,
            Direction = direction,
            SizeBefore = isDirectory ? null : size,
            ModifiedBeforeUtc = modifiedUtc
        });
    }

    /// <summary>
    /// Ends the run. Returns at once with the writer's task: it drains the remaining rows, adds
    /// the failures, pairs moves and writes the final status. The task never faults; callers
    /// do not need to await it (a sync result must never wait for its history).
    /// </summary>
    public Task CompleteAsync(SyncRunStatus status, string? errorCode = null,
        IReadOnlyCollection<SyncFailure>? failures = null)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
            return _writer;
        _status = status;
        _errorCode = errorCode;
        _failures = failures?.ToArray() ?? [];
        _channel.Writer.TryComplete();
        return _writer;
    }

    private bool Count(SyncRunAction action, SyncRunDirection direction, long transferredBytes)
    {
        if (Volatile.Read(ref _completed) != 0)
            return false;
        Interlocked.Increment(ref _counts[(int)action * 2 + (int)direction]);
        if (transferredBytes > 0)
            Interlocked.Add(ref direction == SyncRunDirection.ToLocal ? ref _bytesDownloaded : ref _bytesUploaded,
                transferredBytes);
        return true;
    }

    /// <summary>The share-relative path, or <c>null</c> (detail list truncated) when the column cannot hold it.</summary>
    private string? Relative(string path)
    {
        string relative = ShareRelativePath.Normalize(path);
        if (relative.Length <= MaxPathLength)
            return relative;
        Volatile.Write(ref _truncated, 1);
        return null;
    }

    /// <summary>Claims a detail row before anything is allocated; past the cap only counters move.</summary>
    private bool TryReserve()
    {
        if (Interlocked.Increment(ref _accepted) <= _itemCap)
            return true;
        Volatile.Write(ref _truncated, 1);
        return false;
    }

    private void Write(SyncRunItem item)
    {
        item.RunId = _run.Id;
        item.SyncDefinitionId = _run.SyncDefinitionId;
        if (!_channel.Writer.TryWrite(item))
            Volatile.Write(ref _truncated, 1);
    }
}
