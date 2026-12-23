using System.Text;
using System.Globalization;
using Kaimo_File_Server.Core.Language;
using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Infrastructure.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Logging;

public sealed class LogArchiveTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kaimo-log-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Provider_archives_information_despite_global_warning_filter()
    {
        var options = Options.Create(new LogArchiveOptions
        {
            RootPath = _root,
            Source = "web",
            Instance = "test-instance"
        });
        using var provider = new LogArchiveLoggerProvider(options);
        await provider.StartAsync(CancellationToken.None);
        using var factory = LoggerFactory.Create(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Warning);
            logging.AddFilter<LogArchiveLoggerProvider>(
                (_, level) => level >= LogLevel.Information && level != LogLevel.None);
            logging.AddProvider(provider);
        });

        var logger = factory.CreateLogger("Kaimo.Tests.Archive");
        logger.LogDebug("not archived");
        using (logger.BeginScope("outer-scope"))
        using (logger.BeginScope("inner-scope"))
            logger.LogInformation(new EventId(42, "ArchiveTest"), "stored value {Value}", 123);
        logger.LogError(new InvalidOperationException("broken"), "failure");
        // The generated bootstrap admin password must never be persisted in the archive.
        logger.LogWarning(LogEvents.SeedBootstrapAdminPassword, "one-time password: {Password}", "s3cret-bootstrap");
        await provider.StopAsync(CancellationToken.None);

        var reader = new FileLogArchiveReader(options);
        var result = await reader.QueryAsync(new LogArchiveQuery(["web"]));

        Assert.Equal(2, result.Entries.Count);
        Assert.Contains(result.Entries, entry =>
            entry.Level == LogLevel.Information
            && entry.EventId == 42
            && entry.Properties?["Value"] == "123"
            && entry.Scopes!.SequenceEqual(["outer-scope", "inner-scope"]));
        Assert.Contains(result.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Exception?.Contains("InvalidOperationException") == true);
        Assert.DoesNotContain(result.Entries, entry => entry.Message.Contains("s3cret-bootstrap"));
    }

    [Fact]
    public async Task Reader_filters_search_and_streams_complete_download()
    {
        var sourceDirectory = Path.Combine(_root, "host", "2026", "08", "02");
        Directory.CreateDirectory(sourceDirectory);
        var path = Path.Combine(sourceDirectory, "host-test-20260802T000000Z-000.ndjson");
        var lines = new[]
        {
            "{\"timestampUtc\":\"2026-08-02T00:00:00Z\",\"sequence\":1,\"level\":\"Information\",\"service\":\"host\",\"instance\":\"a\",\"category\":\"Worker\",\"eventId\":0,\"message\":\"started\"}",
            "{\"timestampUtc\":\"2026-08-02T00:00:01Z\",\"sequence\":2,\"level\":\"Warning\",\"service\":\"host\",\"instance\":\"a\",\"category\":\"Worker\",\"eventId\":0,\"message\":\"disk almost full\"}",
            "{\"timestampUtc\":\"2026-08-02T00:00:02Z\",\"sequence\":3,\"level\":\"Error\",\"service\":\"host\",\"instance\":\"a\",\"category\":\"Worker\",\"eventId\":0,\"message\":\"disk full\"}"
        };
        await File.WriteAllLinesAsync(path, lines);
        var options = Options.Create(new LogArchiveOptions { RootPath = _root });
        var reader = new FileLogArchiveReader(options);

        var result = await reader.QueryAsync(new LogArchiveQuery(
            ["host"], LogLevel.Warning, "disk", Limit: 1));
        Assert.Single(result.Entries);
        Assert.True(result.HasMore);
        Assert.Equal(LogLevel.Error, result.Entries[0].Level);

        await using var download = new MemoryStream();
        await reader.WriteDownloadAsync(
            new LogArchiveQuery(["host"], LogLevel.Warning, "disk"), download);
        var text = Encoding.UTF8.GetString(download.ToArray());
        Assert.DoesNotContain("started", text);
        Assert.Contains("disk almost full", text);
        Assert.Contains("disk full", text);
    }

    [Fact]
    public async Task Reader_reads_newest_entries_across_multiple_tail_blocks()
    {
        var sourceDirectory = Path.Combine(_root, "web", "2026", "08", "02");
        Directory.CreateDirectory(sourceDirectory);
        var path = Path.Combine(sourceDirectory, "web-test-20260802T000000Z-000.ndjson");
        await using (var stream = File.CreateText(path))
        {
            for (var sequence = 1; sequence <= 2500; sequence++)
            {
                await stream.WriteLineAsync(
                    $"{{\"timestampUtc\":\"2026-08-02T00:00:00Z\",\"sequence\":{sequence}," +
                    "\"level\":\"Information\",\"service\":\"web\",\"instance\":\"a\"," +
                    $"\"category\":\"Worker\",\"eventId\":0,\"message\":\"entry-{sequence:D4}-" +
                    new string('x', 80) + "\"}");
            }
        }

        var reader = new FileLogArchiveReader(Options.Create(new LogArchiveOptions { RootPath = _root }));
        var result = await reader.QueryAsync(new LogArchiveQuery(["web"], Limit: 3));

        Assert.Equal([2500L, 2499L, 2498L], result.Entries.Select(entry => entry.Sequence));
        Assert.True(result.HasMore);

        // The row limit is for the list only; a download holds every match.
        await using var download = new MemoryStream();
        await reader.WriteDownloadAsync(new LogArchiveQuery(["web"], Limit: 3), download);
        Assert.Equal(2500, Encoding.UTF8.GetString(download.ToArray()).Count(c => c == '\n'));
    }

    [Fact]
    public async Task Reader_selects_the_day_of_the_viewer_time_zone_across_utc_folders()
    {
        // Berlin (CEST) Aug 2 = 2026-08-01T22:00Z .. 2026-08-02T22:00Z.
        static string Line(string ts, int seq, string msg)
            => $"{{\"timestampUtc\":\"{ts}\",\"sequence\":{seq},\"level\":\"Warning\",\"service\":\"samba\",\"instance\":\"a\",\"category\":\"Samba\",\"eventId\":0,\"message\":\"{msg}\"}}\n";
        var firstDay = Path.Combine(_root, "samba", "2026", "08", "01");
        var secondDay = Path.Combine(_root, "samba", "2026", "08", "02");
        Directory.CreateDirectory(firstDay);
        Directory.CreateDirectory(secondDay);
        await File.WriteAllTextAsync(Path.Combine(firstDay, "samba-test-20260801T000000Z-000.ndjson"),
            Line("2026-08-01T21:59:00Z", 1, "before") + Line("2026-08-01T22:30:00Z", 2, "early"));
        await File.WriteAllTextAsync(Path.Combine(secondDay, "samba-test-20260802T000000Z-000.ndjson"),
            Line("2026-08-02T12:00:00Z", 3, "noon") + Line("2026-08-02T22:00:00Z", 4, "after"));

        var reader = new FileLogArchiveReader(Options.Create(new LogArchiveOptions { RootPath = _root }));
        var result = await reader.QueryAsync(new LogArchiveQuery(["samba"], UtcDate: new DateOnly(2026, 8, 2), DateZoneId: "Europe/Berlin"));

        Assert.Equal(["noon", "early"], result.Entries.Select(e => e.Message));
    }

    [Fact]
    public async Task Reader_limits_query_and_download_to_selected_utc_day()
    {
        var firstDay = Path.Combine(_root, "samba", "2026", "08", "01");
        var secondDay = Path.Combine(_root, "samba", "2026", "08", "02");
        Directory.CreateDirectory(firstDay);
        Directory.CreateDirectory(secondDay);
        await File.WriteAllTextAsync(
            Path.Combine(firstDay, "samba-test-20260801T000000Z-000.ndjson"),
            "{\"timestampUtc\":\"2026-08-01T23:59:59Z\",\"sequence\":1,\"level\":\"Warning\",\"service\":\"samba\",\"instance\":\"a\",\"category\":\"Samba\",\"eventId\":0,\"message\":\"older\"}\n");
        await File.WriteAllTextAsync(
            Path.Combine(secondDay, "samba-test-20260802T000000Z-000.ndjson"),
            "{\"timestampUtc\":\"2026-08-02T00:00:00Z\",\"sequence\":2,\"level\":\"Warning\",\"service\":\"samba\",\"instance\":\"a\",\"category\":\"Samba\",\"eventId\":0,\"message\":\"newer\"}\n");

        var reader = new FileLogArchiveReader(Options.Create(new LogArchiveOptions { RootPath = _root }));
        var date = new DateOnly(2026, 8, 1);
        var result = await reader.QueryAsync(new LogArchiveQuery(["samba"], UtcDate: date));
        Assert.Single(result.Entries);
        Assert.Equal("older", result.Entries[0].Message);

        await using var download = new MemoryStream();
        await reader.WriteDownloadAsync(new LogArchiveQuery(["samba"], UtcDate: date), download);
        var text = Encoding.UTF8.GetString(download.ToArray());
        Assert.Contains("older", text);
        Assert.DoesNotContain("newer", text);
    }

    private async Task WriteSambaDaysAsync(params int[] days)
    {
        foreach (var day in days)
        {
            var directory = Path.Combine(_root, "samba", "2026", "08", day.ToString("00"));
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(
                Path.Combine(directory, $"samba-test-202608{day:00}T000000Z-000.ndjson"),
                $"{{\"timestampUtc\":\"2026-08-{day:00}T12:00:00Z\",\"sequence\":{day},\"level\":\"Warning\",\"service\":\"samba\",\"instance\":\"a\",\"category\":\"Samba\",\"eventId\":0,\"message\":\"day-{day:00}\"}}\n");
        }
    }

    [Fact]
    public async Task Reader_limits_query_and_download_to_selected_day_range()
    {
        await WriteSambaDaysAsync(1, 2, 3, 4);
        var reader = new FileLogArchiveReader(Options.Create(new LogArchiveOptions { RootPath = _root }));
        var query = new LogArchiveQuery(["samba"], UtcDate: new DateOnly(2026, 8, 2), UtcDateTo: new DateOnly(2026, 8, 3));

        var result = await reader.QueryAsync(query);
        Assert.Equal(["day-03", "day-02"], result.Entries.Select(e => e.Message));

        await using var download = new MemoryStream();
        await reader.WriteDownloadAsync(query, download);
        var text = Encoding.UTF8.GetString(download.ToArray());
        Assert.Contains("day-02", text);
        Assert.Contains("day-03", text);
        Assert.DoesNotContain("day-01", text);
        Assert.DoesNotContain("day-04", text);
    }

    [Fact]
    public async Task Reader_treats_a_reversed_range_like_the_ordered_one()
    {
        await WriteSambaDaysAsync(1, 2, 3, 4);
        var reader = new FileLogArchiveReader(Options.Create(new LogArchiveOptions { RootPath = _root }));

        var result = await reader.QueryAsync(new LogArchiveQuery(
            ["samba"], UtcDate: new DateOnly(2026, 8, 3), UtcDateTo: new DateOnly(2026, 8, 2)));

        Assert.Equal(["day-03", "day-02"], result.Entries.Select(e => e.Message));
    }

    [Fact]
    public async Task Reader_without_start_day_returns_everything_up_to_the_end_day()
    {
        await WriteSambaDaysAsync(1, 2, 3, 4);
        var reader = new FileLogArchiveReader(Options.Create(new LogArchiveOptions { RootPath = _root }));

        var result = await reader.QueryAsync(new LogArchiveQuery(["samba"], UtcDateTo: new DateOnly(2026, 8, 2)));

        Assert.Equal(["day-02", "day-01"], result.Entries.Select(e => e.Message));
    }

    [Fact]
    public async Task Reader_range_in_viewer_time_zone_reaches_into_neighbouring_utc_folders()
    {
        // Berlin (CEST) Aug 2..3 = 2026-08-01T22:00Z .. 2026-08-03T22:00Z.
        static string Line(string ts, int seq, string msg)
            => $"{{\"timestampUtc\":\"{ts}\",\"sequence\":{seq},\"level\":\"Warning\",\"service\":\"samba\",\"instance\":\"a\",\"category\":\"Samba\",\"eventId\":0,\"message\":\"{msg}\"}}\n";
        foreach (var (day, content) in new[]
                 {
                     ("01", Line("2026-08-01T21:59:00Z", 1, "before") + Line("2026-08-01T22:30:00Z", 2, "early")),
                     ("03", Line("2026-08-03T12:00:00Z", 3, "noon")),
                     ("04", Line("2026-08-03T22:00:00Z", 4, "after"))
                 })
        {
            var directory = Path.Combine(_root, "samba", "2026", "08", day);
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, $"samba-test-202608{day}T000000Z-000.ndjson"), content);
        }
        var reader = new FileLogArchiveReader(Options.Create(new LogArchiveOptions { RootPath = _root }));

        var result = await reader.QueryAsync(new LogArchiveQuery(
            ["samba"], UtcDate: new DateOnly(2026, 8, 2), UtcDateTo: new DateOnly(2026, 8, 3), DateZoneId: "Europe/Berlin"));

        Assert.Equal(["noon", "early"], result.Entries.Select(e => e.Message));
    }

    [Fact]
    public async Task Reader_writes_human_readable_download_with_indented_exception()
    {
        var day = Path.Combine(_root, "web", "2026", "08", "02");
        Directory.CreateDirectory(day);
        await File.WriteAllTextAsync(
            Path.Combine(day, "web-test-20260802T000000Z-000.ndjson"),
            "{\"timestampUtc\":\"2026-08-02T10:11:12.5Z\",\"sequence\":1,\"level\":\"Error\",\"service\":\"web\",\"instance\":\"a\",\"category\":\"App.Worker\",\"eventId\":0,\"message\":\"boom\",\"exception\":\"line1\\nline2\"}\n");

        var reader = new FileLogArchiveReader(Options.Create(new LogArchiveOptions { RootPath = _root }));
        await using var download = new MemoryStream();
        await reader.WriteDownloadAsync(new LogArchiveQuery(["web"]), download, readable: true);
        var text = Encoding.UTF8.GetString(download.ToArray());

        Assert.Contains("2026-08-02 10:11:12.500Z ERROR", text);
        Assert.Contains("[web] App.Worker — boom", text);
        Assert.Contains("\n    line1\n    line2", text); // exception indented, not raw JSON
        Assert.DoesNotContain("\"timestampUtc\"", text);
    }

    [Fact]
    public async Task Reader_filters_by_selected_levels_as_allow_list()
    {
        var day = Path.Combine(_root, "web", "2026", "08", "02");
        Directory.CreateDirectory(day);
        await File.WriteAllLinesAsync(Path.Combine(day, "web-test-20260802T000000Z-000.ndjson"), new[]
        {
            "{\"timestampUtc\":\"2026-08-02T00:00:00Z\",\"sequence\":1,\"level\":\"Information\",\"service\":\"web\",\"instance\":\"a\",\"category\":\"C\",\"eventId\":0,\"message\":\"info\"}",
            "{\"timestampUtc\":\"2026-08-02T00:00:01Z\",\"sequence\":2,\"level\":\"Warning\",\"service\":\"web\",\"instance\":\"a\",\"category\":\"C\",\"eventId\":0,\"message\":\"warn\"}",
            "{\"timestampUtc\":\"2026-08-02T00:00:02Z\",\"sequence\":3,\"level\":\"Error\",\"service\":\"web\",\"instance\":\"a\",\"category\":\"C\",\"eventId\":0,\"message\":\"err\"}"
        });
        var reader = new FileLogArchiveReader(Options.Create(new LogArchiveOptions { RootPath = _root }));

        // Allow-list picks exactly the chosen levels, regardless of order/threshold.
        var selected = await reader.QueryAsync(new LogArchiveQuery(["web"], Levels: [LogLevel.Information, LogLevel.Error]));
        Assert.Equal(["err", "info"], selected.Entries.Select(entry => entry.Message));

        // Empty allow-list matches nothing.
        var none = await reader.QueryAsync(new LogArchiveQuery(["web"], Levels: []));
        Assert.Empty(none.Entries);

        // Without a level set, MinimumLevel still applies as a lower bound.
        var minimum = await reader.QueryAsync(new LogArchiveQuery(["web"], MinimumLevel: LogLevel.Warning));
        Assert.Equal(["err", "warn"], minimum.Entries.Select(entry => entry.Message));
    }

    [Fact]
    public async Task Reader_finds_non_ascii_search_term_escaped_on_disk()
    {
        // The writer escapes umlauts as \u00.. on disk, so the raw-line search
        // fast-path must fall back to full parsing for non-ASCII terms.
        var day = Path.Combine(_root, "web", "2026", "08", "02");
        Directory.CreateDirectory(day);
        var json = System.Text.Json.JsonSerializer.Serialize(
            new LogArchiveEntry
            {
                TimestampUtc = new DateTimeOffset(2026, 8, 2, 0, 0, 0, TimeSpan.Zero),
                Sequence = 1,
                Level = LogLevel.Error,
                Service = "web",
                Instance = "a",
                Category = "C",
                Message = "Datei zu groß"
            },
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
            {
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            });
        Assert.Contains("\\u00", json); // guard: the umlaut really is escaped on disk
        await File.WriteAllLinesAsync(Path.Combine(day, "web-test-20260802T000000Z-000.ndjson"), [json]);
        var reader = new FileLogArchiveReader(Options.Create(new LogArchiveOptions { RootPath = _root }));

        var result = await reader.QueryAsync(new LogArchiveQuery(["web"], SearchText: "groß"));
        Assert.Equal("Datei zu groß", Assert.Single(result.Entries).Message);
    }

    [Fact]
    public async Task Reader_returns_empty_result_when_archive_does_not_exist()
    {
        var reader = new FileLogArchiveReader(Options.Create(new LogArchiveOptions { RootPath = _root }));

        Assert.Empty(await reader.GetSourcesAsync());
        var result = await reader.QueryAsync(new LogArchiveQuery(["samba"]));
        Assert.Empty(result.Entries);
        Assert.False(result.HasMore);

        await using var download = new MemoryStream();
        await reader.WriteDownloadAsync(
            new LogArchiveQuery(["samba"], UtcDate: new DateOnly(2026, 8, 2)), download);
        Assert.Empty(download.ToArray());
    }

    [Fact]
    public async Task Reader_excludes_message_prefixes_from_query_and_download()
    {
        var sourceDirectory = Path.Combine(_root, "web", "2026", "08", "02");
        Directory.CreateDirectory(sourceDirectory);
        var path = Path.Combine(sourceDirectory, "web-test-20260802T000000Z-000.ndjson");
        var lines = new[]
        {
            "{\"timestampUtc\":\"2026-08-02T00:00:00Z\",\"sequence\":1,\"level\":\"Information\",\"service\":\"web\",\"instance\":\"a\",\"category\":\"Health\",\"eventId\":0,\"message\":\"Health check completed\"}",
            "{\"timestampUtc\":\"2026-08-02T00:00:01Z\",\"sequence\":2,\"level\":\"Warning\",\"service\":\"web\",\"instance\":\"a\",\"category\":\"Health\",\"eventId\":0,\"message\":\"health check failed\"}",
            "{\"timestampUtc\":\"2026-08-02T00:00:02Z\",\"sequence\":3,\"level\":\"Information\",\"service\":\"web\",\"instance\":\"a\",\"category\":\"Worker\",\"eventId\":0,\"message\":\"Worker health check completed\"}",
            "{\"timestampUtc\":\"2026-08-02T00:00:03Z\",\"sequence\":4,\"level\":\"Information\",\"service\":\"web\",\"instance\":\"a\",\"category\":\"Worker\",\"eventId\":0,\"message\":\"normal operation\"}"
        };
        await File.WriteAllLinesAsync(path, lines);
        var reader = new FileLogArchiveReader(Options.Create(new LogArchiveOptions { RootPath = _root }));
        var query = new LogArchiveQuery(["web"], ExcludedMessagePrefixes: ["  HEALTH CHECK  "]);

        var result = await reader.QueryAsync(query);
        Assert.Equal([4L, 3L], result.Entries.Select(entry => entry.Sequence));

        await using var download = new MemoryStream();
        await reader.WriteDownloadAsync(query, download);
        var text = Encoding.UTF8.GetString(download.ToArray());
        Assert.DoesNotContain("Health check completed", text);
        Assert.DoesNotContain("health check failed", text);
        Assert.Contains("Worker health check completed", text);
        Assert.Contains("normal operation", text);

        var boundedResult = await reader.QueryAsync(new LogArchiveQuery(
            ["web"],
            ExcludedMessagePrefixes: ["unused-1", "unused-2", "unused-3", "unused-4", "unused-5", "normal"]));
        Assert.Contains(boundedResult.Entries, entry => entry.Message == "normal operation");
    }

    [Theory]
    [InlineData("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Information, false)] // the firehose
    [InlineData("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning, true)]      // command warnings kept
    [InlineData("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Error, true)]        // command errors kept
    [InlineData("Kaimo.File.Server.Worker", LogLevel.Information, true)]                        // normal Information kept
    [InlineData("Kaimo.File.Server.Worker", LogLevel.Debug, false)]                             // below Information dropped
    [InlineData("Any.Category", LogLevel.None, false)]
    public void Archive_filter_caps_db_command_noise_but_keeps_other_information(
        string category, LogLevel level, bool expected)
        => Assert.Equal(expected, LogArchiveBuilderExtensions.ShouldArchive(category, level));

    [Fact]
    public void Log_viewer_resources_exist_in_default_and_german_cultures()
    {
        var keys = new[]
        {
            "Web_Perm_ViewSystemLogs",
            "Web_Settings_LogViewer_Category",
            "Web_Settings_LogViewer_Area",
            "Web_Settings_LogViewer_Area_Accounts",
            "Web_Settings_LogViewer_Area_Backup",
            "Web_Settings_LogViewer_Area_Files",
            "Web_Settings_LogViewer_Area_Permissions",
            "Web_Settings_LogViewer_Area_Search",
            "Web_Settings_LogViewer_Area_Smb",
            "Web_Settings_LogViewer_Area_Sync",
            "Web_Settings_LogViewer_Area_System",
            "Web_Settings_LogViewer_Areas",
            "Web_Settings_LogViewer_AreasHint",
            "Web_Settings_LogViewer_DebugMode",
            "Web_Settings_LogViewer_DebugModeTitle",
            "Web_Settings_LogViewer_Filter",
            "Web_Settings_LogViewer_FilterCount",
            "Web_Settings_LogViewer_FilterRemove",
            "Web_Settings_LogViewer_FilterReset",
            "Web_Settings_LogViewer_Object",
            "Web_Settings_LogViewer_ObjectAll",
            "Web_Settings_LogViewer_ObjectSelect",
            "Web_Settings_LogViewer_ObjectsFailed",
            "Web_Settings_LogViewer_Run",
            "Web_Settings_LogViewer_RunAll",
            "Web_Settings_LogViewer_RunNeedsObject",
            "Web_Settings_LogViewer_RunNone",
            "Web_Settings_LogViewer_Description",
            "Web_Settings_LogViewer_Details",
            "Web_Settings_LogViewer_Download",
            "Web_Settings_LogViewer_DownloadDateUtc",
            "Web_Settings_LogViewer_DownloadAllDays",
            "Web_Settings_LogViewer_DownloadByService",
            "Web_Settings_LogViewer_DownloadByServiceHelp",
            "Web_Settings_LogViewer_DownloadByTime",
            "Web_Settings_LogViewer_DownloadByTimeHelp",
            "Web_Settings_LogViewer_DownloadEverything",
            "Web_Settings_LogViewer_DownloadEverythingHelp",
            "Web_Settings_LogViewer_DownloadFormat",
            "Web_Settings_LogViewer_DownloadJson",
            "Web_Settings_LogViewer_DownloadJsonHelp",
            "Web_Settings_LogViewer_DownloadObject",
            "Web_Settings_LogViewer_DownloadObjectHelp",
            "Web_Settings_LogViewer_DownloadObjectMissing",
            "Web_Settings_LogViewer_DownloadOrder",
            "Web_Settings_LogViewer_DownloadRunHelp",
            "Web_Settings_LogViewer_DownloadScope",
            "Web_Settings_LogViewer_DownloadSince",
            "Web_Settings_LogViewer_DownloadText",
            "Web_Settings_LogViewer_DownloadTextHelp",
            "Web_Settings_LogViewer_DownloadTitle",
            "Web_Settings_LogViewer_DownloadUntil",
            "Web_Settings_LogViewer_DownloadView",
            "Web_Settings_LogViewer_DownloadViewHelp",
            "Web_Settings_LogViewer_DownloadViewMissing",
            "Web_Settings_LogViewer_Empty",
            "Web_Settings_LogViewer_Event",
            "Web_Settings_LogViewer_ExcludeAdd",
            "Web_Settings_LogViewer_ExcludeHint",
            "Web_Settings_LogViewer_ExcludePlaceholder",
            "Web_Settings_LogViewer_ExcludePrefixes",
            "Web_Settings_LogViewer_ExcludeRemove",
            "Web_Settings_LogViewer_HasMore",
            "Web_Settings_LogViewer_Instance",
            "Web_Settings_LogViewer_LevelCritical",
            "Web_Settings_LogViewer_LevelError",
            "Web_Settings_LogViewer_LevelInformation",
            "Web_Settings_LogViewer_LevelWarning",
            "Web_Settings_LogViewer_Live",
            "Web_Settings_LogViewer_LiveTitle",
            "Web_Settings_LogViewer_Levels",
            "Web_Settings_LogViewer_LevelsNone",
            "Web_Settings_LogViewer_NoSources",
            "Web_Settings_LogViewer_Next",
            "Web_Settings_LogViewer_Page",
            "Web_Settings_LogViewer_Paused",
            "Web_Settings_LogViewer_Prev",
            "Web_Settings_LogViewer_ReadFailed",
            "Web_Settings_LogViewer_Refresh",
            "Web_Settings_LogViewer_ResultCount",
            "Web_Settings_LogViewer_Search",
            "Web_Settings_LogViewer_SearchPlaceholder",
            "Web_Settings_LogViewer_Sources",
            "Web_Settings_LogViewer_Title",
            "Web_Settings_LogViewer_Trace",
            "Web_Settings_LogViewer_Unauthorized",
            "Web_Settings_LogViewer_Updating"
        };

        foreach (var key in keys)
        {
            Assert.False(string.IsNullOrWhiteSpace(Resources.ResourceManager.GetString(key, CultureInfo.InvariantCulture)), key);
            Assert.False(string.IsNullOrWhiteSpace(Resources.ResourceManager.GetString(key, CultureInfo.GetCultureInfo("de"))), key);
        }
    }

    [Fact]
    public void Dispose_CalledRepeatedly_DoesNotThrow()
    {
        var provider = new LogArchiveLoggerProvider(Options.Create(new LogArchiveOptions { RootPath = _root }));

        provider.Dispose();
        Exception? error = Record.Exception(provider.Dispose);

        Assert.Null(error);
    }

    [Fact]
    public async Task HostShutdown_WithRealRegistration_DoesNotThrow()
    {
        // Regression: AddLogArchive registers the provider as singleton, ILoggerProvider and
        // hosted service; the container disposes it once per registration on shutdown.
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration[$"{LogArchiveOptions.SectionName}:RootPath"] = _root;
        builder.AddLogArchive("test");
        using var host = builder.Build();
        await host.StartAsync();
        await host.StopAsync();

        Exception? error = Record.Exception(host.Dispose);

        Assert.Null(error);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
        return Task.CompletedTask;
    }
}
