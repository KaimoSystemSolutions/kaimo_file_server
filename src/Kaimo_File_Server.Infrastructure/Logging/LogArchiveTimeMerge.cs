using System.Runtime.CompilerServices;
using Kaimo_File_Server.Core.Logging;

namespace Kaimo_File_Server.Infrastructure.Logging;

/// <summary>Merges archive files into one stream in time order without loading them into memory.</summary>
internal static class LogArchiveTimeMerge
{
    // Threads take their timestamp before they queue the line, so neighbouring lines of a file can be
    // swapped. Holding this many lines per file puts them in order.
    // ponytail: a line displaced further than this stays out of order; raise it if that ever shows up.
    private const int LookAhead = 64;

    /// <summary>Lines with the same time stay together per file, in the order they were written.</summary>
    public static async IAsyncEnumerable<(LogArchiveEntry Entry, string Line)> MergeAsync(
        IEnumerable<IAsyncEnumerable<(LogArchiveEntry Entry, string Line)>> files,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var readers = files.Select(file => file.GetAsyncEnumerator(cancellationToken)).ToArray();
        var pending = new PriorityQueue<(LogArchiveEntry Entry, string Line), (DateTimeOffset Time, int File, long Sequence)>();

        async ValueTask<bool> ReadNextAsync(int file)
        {
            if (!await readers[file].MoveNextAsync())
                return false;
            var next = readers[file].Current;
            pending.Enqueue(next, (next.Entry.TimestampUtc, file, next.Entry.Sequence));
            return true;
        }

        try
        {
            for (var file = 0; file < readers.Length; file++)
                for (var held = 0; held < LookAhead && await ReadNextAsync(file); held++) { }

            while (pending.TryDequeue(out var next, out var key))
            {
                yield return next;
                await ReadNextAsync(key.File);
            }
        }
        finally
        {
            foreach (var reader in readers)
                await reader.DisposeAsync();
        }
    }
}
