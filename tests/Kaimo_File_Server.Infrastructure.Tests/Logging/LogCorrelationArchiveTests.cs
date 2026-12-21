using System.Text;
using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Infrastructure.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Logging;

/// <summary>
/// Entries written inside a <see cref="LogCorrelation"/> scope carry the object and run they
/// belong to, so one sync, connection, backup job or repository can be found across sources.
/// </summary>
public sealed class LogCorrelationArchiveTests : IAsyncLifetime
{
    private static readonly Guid SyncId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid ConnectionId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid RunA = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid RunB = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kaimo-log-tests", Guid.NewGuid().ToString("N"));

    private IOptions<LogArchiveOptions> Options(string source = "web")
        => Microsoft.Extensions.Options.Options.Create(new LogArchiveOptions
        {
            RootPath = _root,
            Source = source,
            Instance = "test-instance"
        });

    private async Task WriteAsync(Action<ILogger> write, string source = "web")
    {
        using var provider = new LogArchiveLoggerProvider(Options(source));
        await provider.StartAsync(CancellationToken.None);
        using (var factory = LoggerFactory.Create(logging =>
               {
                   logging.SetMinimumLevel(LogLevel.Information);
                   logging.AddProvider(provider);
               }))
        {
            write(factory.CreateLogger("Kaimo.Tests.Correlation"));
        }
        await provider.StopAsync(CancellationToken.None);
    }

    private static LogCorrelation SyncRun(Guid run)
        => LogCorrelation.For(LogCorrelation.Sync, SyncId, "Büro NAS")
            .And(LogCorrelation.Connection, ConnectionId, "B2")
            .WithRun(run, "push");

    [Fact]
    public async Task Provider_writes_correlation_as_context_and_not_as_text_scope()
    {
        await WriteAsync(logger =>
        {
            logger.LogInformation("before");
            using (logger.BeginScope(SyncRun(RunA)))
            using (logger.BeginScope("plain-scope"))
                logger.LogInformation("inside");
            logger.LogInformation("after");
        });

        var entries = (await new FileLogArchiveReader(Options()).QueryAsync(new LogArchiveQuery(["web"]))).Entries;

        var inside = Assert.Single(entries, e => e.Message == "inside");
        Assert.Equal(LogCorrelation.Format(SyncId), inside.Context![LogCorrelation.Sync]);
        Assert.Equal("Büro NAS", inside.Context[LogCorrelation.NameKey(LogCorrelation.Sync)]);
        Assert.Equal(LogCorrelation.Format(ConnectionId), inside.Context[LogCorrelation.Connection]);
        Assert.Equal(LogCorrelation.Format(RunA), inside.Context[LogCorrelation.Run]);
        Assert.Equal("push", inside.Context[LogCorrelation.Operation]);
        Assert.Equal(["plain-scope"], inside.Scopes);
        Assert.Null(Assert.Single(entries, e => e.Message == "before").Context);
        Assert.Null(Assert.Single(entries, e => e.Message == "after").Context);
    }

    [Fact]
    public async Task Provider_merges_nested_correlations_and_the_inner_one_wins()
    {
        await WriteAsync(logger =>
        {
            using (logger.BeginScope(LogCorrelation.For(LogCorrelation.Connection, ConnectionId, "B2").WithRun(RunA)))
            using (logger.BeginScope(LogCorrelation.For(LogCorrelation.Sync, SyncId).WithRun(RunB)))
                logger.LogInformation("nested");
        });

        var entry = Assert.Single((await new FileLogArchiveReader(Options()).QueryAsync(new LogArchiveQuery(["web"]))).Entries);

        Assert.Equal(LogCorrelation.Format(ConnectionId), entry.Context![LogCorrelation.Connection]);
        Assert.Equal(LogCorrelation.Format(SyncId), entry.Context[LogCorrelation.Sync]);
        Assert.Equal(LogCorrelation.Format(RunB), entry.Context[LogCorrelation.Run]);
    }

    [Fact]
    public async Task Reader_filters_query_and_download_by_context_across_sources()
    {
        await WriteAsync(logger =>
        {
            using (logger.BeginScope(SyncRun(RunA)))
                logger.LogWarning("web run a");
            using (logger.BeginScope(SyncRun(RunB)))
                logger.LogWarning("web run b");
            logger.LogWarning("web unrelated");
        });
        await WriteAsync(logger =>
        {
            using (logger.BeginScope(SyncRun(RunA)))
                logger.LogWarning("host run a");
        }, source: "host");
        // A line written before correlation existed has no context at all.
        var legacyDay = Path.Combine(_root, "host", DateTime.UtcNow.ToString("yyyy"), DateTime.UtcNow.ToString("MM"), DateTime.UtcNow.ToString("dd"));
        Directory.CreateDirectory(legacyDay);
        await File.WriteAllTextAsync(Path.Combine(legacyDay, "host-legacy-20200101T000000Z-000.ndjson"),
            $"{{\"timestampUtc\":\"{DateTime.UtcNow:O}\",\"sequence\":1,\"level\":\"Warning\",\"service\":\"host\",\"instance\":\"a\",\"category\":\"Old\",\"eventId\":0,\"message\":\"legacy\"}}\n");
        var reader = new FileLogArchiveReader(Options());

        var byRun = await reader.QueryAsync(new LogArchiveQuery(["web", "host"],
            Context: new Dictionary<string, string> { [LogCorrelation.Run] = LogCorrelation.Format(RunA) }));
        var bySync = await reader.QueryAsync(new LogArchiveQuery(["web", "host"],
            Context: new Dictionary<string, string> { [LogCorrelation.Sync] = SyncId.ToString("D").ToUpperInvariant() }));
        var unfiltered = await reader.QueryAsync(new LogArchiveQuery(["web", "host"]));
        await using var download = new MemoryStream();
        await reader.WriteDownloadAsync(new LogArchiveQuery(["web", "host"],
            Context: new Dictionary<string, string> { [LogCorrelation.Run] = LogCorrelation.Format(RunA) }), download);
        var downloaded = Encoding.UTF8.GetString(download.ToArray());

        Assert.Equal(["host run a", "web run a"], byRun.Entries.Select(e => e.Message).Order());
        Assert.Equal(3, bySync.Entries.Count);
        Assert.Equal(5, unfiltered.Entries.Count);
        Assert.Contains("web run a", downloaded);
        Assert.Contains("host run a", downloaded);
        Assert.DoesNotContain("web run b", downloaded);
        Assert.DoesNotContain("legacy", downloaded);
    }

    [Fact]
    public async Task Search_finds_entries_by_correlated_object_name_even_with_umlauts()
    {
        await WriteAsync(logger =>
        {
            using (logger.BeginScope(SyncRun(RunA)))
                logger.LogWarning("transfer failed");
            logger.LogWarning("other failure");
        });

        var result = await new FileLogArchiveReader(Options()).QueryAsync(new LogArchiveQuery(["web"], SearchText: "büro"));

        Assert.Equal("transfer failed", Assert.Single(result.Entries).Message);
    }

    [Fact]
    public async Task Readable_download_appends_the_context_to_the_line()
    {
        await WriteAsync(logger =>
        {
            using (logger.BeginScope(LogCorrelation.For(LogCorrelation.BackupJob, SyncId, "Nightly").WithRun(RunA, "backup")))
                logger.LogWarning("snapshot slow");
        });

        await using var download = new MemoryStream();
        await new FileLogArchiveReader(Options()).WriteDownloadAsync(new LogArchiveQuery(["web"]), download, readable: true);
        var text = Encoding.UTF8.GetString(download.ToArray());

        Assert.Contains(
            "snapshot slow [backup-job=11111111-1111-1111-1111-111111111111 backup-job.name=Nightly " +
            "run=33333333-3333-3333-3333-333333333333 operation=backup]",
            text);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        return Task.CompletedTask;
    }
}
