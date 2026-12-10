using System.Collections.Concurrent;

namespace Kaimo_File_Server.Core.Storage;

/// <summary>
/// Keeps a free-space reserve on every volume Kaimo writes to. Postgres, the logs and
/// Elasticsearch often share the pool's file system (the sample compose puts all of them
/// under ./data), so a pool filled to the last byte would take logins, ACL checks and SMB
/// authorization down with it. Writes stop at the reserve; the level drives the alerts.
/// Deletes are never checked: they are how space comes back.
/// </summary>
public sealed class DiskSpaceGuard
{
    public const long MinReserveBytes = 2L * 1024 * 1024 * 1024;
    public const double ReserveRatio = 0.05;
    public const double WarningRatio = 0.15;

    // Short enough that a filling disk is noticed within one large upload, long enough that
    // a folder upload of thousands of small files does not statfs for each one.
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5);

    private readonly Func<string, (long Free, long Total)> _probe;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, long Free, long Total)> _cache = new();

    public DiskSpaceGuard(Func<string, (long Free, long Total)>? probe = null, TimeProvider? time = null)
    {
        _probe = probe ?? ProbeDrive;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Bytes that must stay free: 5 % of the volume, at least 2 GiB.</summary>
    public static long ReserveFor(long totalBytes)
        => Math.Max(MinReserveBytes, (long)(totalBytes * ReserveRatio));

    public static DiskSpaceLevel Classify(long freeBytes, long totalBytes)
    {
        var reserve = ReserveFor(totalBytes);
        if (freeBytes <= reserve) return DiskSpaceLevel.Critical;
        // On small disks the reserve exceeds 15 %: warn well before it is reached anyway.
        var warning = Math.Max((long)(totalBytes * WarningRatio), 2 * reserve);
        return freeBytes < warning ? DiskSpaceLevel.Low : DiskSpaceLevel.Ok;
    }

    /// <summary>A fresh probe (for the monitor); throws when the volume cannot be read.</summary>
    public DiskSpaceStatus GetLevel(string path)
    {
        var (free, total) = Probe(path);
        return new DiskSpaceStatus(Classify(free, total), free, total);
    }

    /// <summary>
    /// Throws <see cref="InsufficientStorageException"/> when writing <paramref name="bytes"/>
    /// (0 = unknown) would leave less than the reserve free. An unreadable fill level lets the
    /// write through: blocking every upload is worse, and the OS still reports a real ENOSPC.
    /// </summary>
    /// <param name="fresh">Skip the cache: for re-checks while a long stream is being written.</param>
    public void EnsureRoomFor(string path, long bytes, bool fresh = false)
    {
        if (!HasRoomFor(path, bytes, fresh))
            throw new InsufficientStorageException(
                "The storage is almost full; Kaimo keeps the rest free for the server itself.");
    }

    /// <summary>The check of <see cref="EnsureRoomFor"/> without the exception.</summary>
    public bool HasRoomFor(string path, long bytes = 0, bool fresh = false)
    {
        long free, total;
        try
        {
            (free, total) = fresh ? Probe(path) : Cached(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
        return free - Math.Max(0, bytes) > ReserveFor(total);
    }

    private (long Free, long Total) Cached(string path)
    {
        var now = _time.GetUtcNow();
        if (_cache.TryGetValue(path, out var hit) && now - hit.At < CacheFor)
            return (hit.Free, hit.Total);
        return Probe(path);
    }

    private (long Free, long Total) Probe(string path)
    {
        var (free, total) = _probe(path);
        _cache[path] = (_time.GetUtcNow(), free, total);
        return (free, total);
    }

    private static (long Free, long Total) ProbeDrive(string path)
    {
        // statvfs on the path itself reports the file system mounted there (Unix); Windows
        // DriveInfo only takes a volume root.
        var drive = new DriveInfo(OperatingSystem.IsWindows()
            ? Path.GetPathRoot(Path.GetFullPath(path)) ?? path
            : path);
        return (drive.AvailableFreeSpace, drive.TotalSize);
    }
}
