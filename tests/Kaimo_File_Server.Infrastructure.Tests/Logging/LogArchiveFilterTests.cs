using System.Text;
using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Infrastructure.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Logging;

/// <summary>Area, background and event filters of the archive reader, for the list and the download.</summary>
public sealed class LogArchiveFilterTests : IAsyncLifetime
{
    private static readonly LogArchiveQuery Everything = new(["web", "samba"]);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kaimo-log-tests", Guid.NewGuid().ToString("N"));
    private FileLogArchiveReader _reader = null!;

    private IOptions<LogArchiveOptions> Options()
        => Microsoft.Extensions.Options.Options.Create(new LogArchiveOptions
        {
            RootPath = _root, Source = "web", Instance = "test-instance"
        });

    public async Task InitializeAsync()
    {
        using var provider = new LogArchiveLoggerProvider(Options());
        await provider.StartAsync(CancellationToken.None);
        using (var factory = LoggerFactory.Create(logging => logging.AddProvider(provider)))
        {
            var web = factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics");
            web.LogInformation("request starting");
            web.LogError("request crashed");
            factory.CreateLogger("Kaimo_File_Server.Web.Components.ViewModels.FileBrowserViewModel")
                .LogInformation("file uploaded");
            factory.CreateLogger("Kaimo_File_Server.SmbBridge.Services.ShareGrpcService")
                .LogInformation(LogEvents.BridgeSharesListed, LogMessages.BridgeSharesListed, 2);
            var sync = factory.CreateLogger("Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync.CloudSyncExecutionService");
            sync.LogInformation(LogEvents.SyncRunStarted, "sync started");
            // A message that quotes a category must not decide where the line belongs.
            sync.LogWarning("upload failed: \"category\":\"Samba\"");
        }
        await provider.StopAsync(CancellationToken.None);

        // The Samba forwarder writes the same format without an event name or context.
        var now = DateTime.UtcNow;
        var samba = Path.Combine(_root, "samba", now.ToString("yyyy"), now.ToString("MM"), now.ToString("dd"));
        Directory.CreateDirectory(samba);
        await File.WriteAllLinesAsync(Path.Combine(samba, "samba-a-20200101T000000Z-000.ndjson"),
        [
            Samba(now, 1, "Information", "debug levels"),
            Samba(now, 2, "Warning", "smbd warning"),
        ]);
        _reader = new FileLogArchiveReader(Options());
    }

    private static string Samba(DateTime time, int sequence, string level, string message)
        => $"{{\"timestampUtc\":\"{time:O}\",\"sequence\":{sequence},\"level\":\"{level}\",\"service\":\"samba\"," +
           $"\"instance\":\"a\",\"category\":\"Samba\",\"eventId\":0,\"message\":\"{message}\"}}";

    private async Task<string[]> MessagesAsync(LogArchiveQuery query)
        => [.. (await _reader.QueryAsync(query)).Entries.Select(e => e.Message).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task Existing_queries_still_return_everything()
        => Assert.Equal(8, (await MessagesAsync(Everything)).Length);

    [Fact]
    public async Task Without_background_only_events_and_problems_remain()
        => Assert.Equal(
            ["file uploaded", "request crashed", "smbd warning", "sync started", "upload failed: \"category\":\"Samba\""],
            await MessagesAsync(Everything with { IncludeBackground = false }));

    [Fact]
    public async Task Picked_areas_are_additive_and_none_picked_means_all()
    {
        Assert.Equal(["file uploaded"], await MessagesAsync(Everything with { Areas = [LogArea.Files] }));
        Assert.Equal(["file uploaded", "sync started", "upload failed: \"category\":\"Samba\""],
            await MessagesAsync(Everything with { Areas = [LogArea.Files, LogArea.Sync] }));
        Assert.Equal(["smbd warning"],
            await MessagesAsync(Everything with { Areas = [LogArea.Smb], IncludeBackground = false }));
        Assert.Equal(8, (await MessagesAsync(Everything with { Areas = [] })).Length);
    }

    [Fact]
    public async Task Event_ids_keep_only_those_events()
        => Assert.Equal(["sync started"],
            await MessagesAsync(Everything with { EventIds = [LogEvents.SyncRunStarted.Id] }));

    [Fact]
    public async Task Download_applies_the_same_filters_as_the_list()
    {
        await using var download = new MemoryStream();
        await _reader.WriteDownloadAsync(
            Everything with { Areas = [LogArea.Sync, LogArea.System], IncludeBackground = false }, download);
        var text = Encoding.UTF8.GetString(download.ToArray());

        Assert.Contains("sync started", text);
        Assert.Contains("request crashed", text);
        Assert.DoesNotContain("request starting", text);
        Assert.DoesNotContain("file uploaded", text);
        Assert.DoesNotContain("smbd warning", text);
    }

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
