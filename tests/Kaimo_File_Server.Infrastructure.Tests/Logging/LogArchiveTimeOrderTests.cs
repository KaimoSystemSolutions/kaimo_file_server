using System.Text;
using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Infrastructure.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Logging;

/// <summary>Downloads in time order across services instead of service by service.</summary>
public sealed class LogArchiveTimeOrderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kaimo-log-tests", Guid.NewGuid().ToString("N"));
    private readonly FileLogArchiveReader _reader;

    public LogArchiveTimeOrderTests()
        => _reader = new FileLogArchiveReader(Options.Create(new LogArchiveOptions { RootPath = _root }));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    // Times are "dd HH:mm:ss.fff" in August 2026.
    private void Write(string service, string instance, params (string Time, string Message)[] lines)
    {
        foreach (var day in lines.GroupBy(line => line.Time[..2]))
        {
            var directory = Path.Combine(_root, service, "2026", "08", day.Key);
            Directory.CreateDirectory(directory);
            File.AppendAllLines(
                Path.Combine(directory, $"{service}-{instance}-202608{day.Key}T000000Z-000.ndjson"),
                day.Select((line, index) =>
                    $"{{\"timestampUtc\":\"2026-08-{day.Key}T{line.Time[3..]}Z\",\"sequence\":{index + 1},\"level\":\"Information\"," +
                    $"\"service\":\"{service}\",\"instance\":\"{instance}\",\"category\":\"C\",\"eventId\":0,\"message\":\"{line.Message}\"}}"));
        }
    }

    private async Task<string[]> DownloadAsync(LogArchiveQuery query)
    {
        await using var stream = new MemoryStream();
        await _reader.WriteDownloadAsync(query, stream, readable: true);
        return Encoding.UTF8.GetString(stream.ToArray())
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line[(line.IndexOf(" — ", StringComparison.Ordinal) + 3)..])
            .ToArray();
    }

    [Fact]
    public async Task Services_are_merged_by_time_across_days()
    {
        Write("host", "a", ("01 10:00:00.000", "h1"), ("01 12:00:00.000", "h2"), ("02 08:00:00.000", "h3"));
        Write("web", "a", ("01 11:00:00.000", "w1"), ("02 07:00:00.000", "w2"), ("02 09:00:00.000", "w3"));
        var query = new LogArchiveQuery(["web", "host"]);

        Assert.Equal(["h1", "h2", "h3", "w1", "w2", "w3"], await DownloadAsync(query));
        Assert.Equal(["h1", "w1", "h2", "w2", "h3", "w3"], await DownloadAsync(query with { OrderByTime = true }));
    }

    // Files are named after the container, so the file order of a service is not its time order.
    [Fact]
    public async Task Containers_of_one_service_are_merged_as_well()
    {
        Write("web", "aaa", ("01 15:00:00.000", "new container"));
        Write("web", "bbb", ("01 09:00:00.000", "old container"));

        Assert.Equal(["old container", "new container"],
            await DownloadAsync(new LogArchiveQuery(["web"], OrderByTime: true)));
    }

    // Threads take their timestamp before they queue the line, so neighbours can be swapped on disk.
    [Fact]
    public async Task Slightly_swapped_lines_of_a_file_are_put_in_order()
    {
        Write("web", "a", ("01 10:00:00.002", "second"), ("01 10:00:00.001", "first"), ("01 10:00:00.003", "third"));

        Assert.Equal(["first", "second", "third"],
            await DownloadAsync(new LogArchiveQuery(["web"], OrderByTime: true)));
    }

    // Samba writes one message as several lines with the same time.
    [Fact]
    public async Task Lines_with_the_same_time_stay_together_per_service()
    {
        Write("samba", "a", ("01 10:00:00.000", "s1"), ("01 10:00:00.000", "s2"), ("01 10:00:00.000", "s3"));
        Write("web", "a", ("01 10:00:00.000", "w1"), ("01 10:00:00.000", "w2"));

        Assert.Equal(["s1", "s2", "s3", "w1", "w2"],
            await DownloadAsync(new LogArchiveQuery(["samba", "web"], OrderByTime: true)));
    }

    [Fact]
    public async Task Filters_apply_and_long_files_are_complete()
    {
        var start = TimeSpan.FromHours(1);
        (string, string)[] Lines(string prefix, int offset) => Enumerable.Range(0, 500)
            .Select(i => ($"01 {start + TimeSpan.FromSeconds(2 * i + offset):hh\\:mm\\:ss\\.fff}", $"{prefix}{i}")).ToArray();
        Write("host", "a", Lines("h", 0));
        Write("web", "a", Lines("w", 1));
        Write("web", "a", ("02 01:00:00.000", "other day"));

        var all = await DownloadAsync(new LogArchiveQuery(["web", "host"], UtcDate: new DateOnly(2026, 8, 1), OrderByTime: true));

        Assert.Equal(Enumerable.Range(0, 500).SelectMany(i => new[] { $"h{i}", $"w{i}" }), all);
        Assert.Equal(["h499"], await DownloadAsync(new LogArchiveQuery(["web", "host"], SearchText: "h499", OrderByTime: true)));
    }
}
