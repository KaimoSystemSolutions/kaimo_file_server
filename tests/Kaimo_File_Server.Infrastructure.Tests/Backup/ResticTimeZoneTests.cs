using Kaimo_File_Server.Infrastructure.Backup;
using Kaimo_File_Server.Infrastructure.Backup.Restic;
using Kaimo_File_Server.Infrastructure.Time;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Backup;

/// <summary>
/// restic groups --keep-daily/weekly/monthly by its own local time; the containers run in UTC,
/// so Kaimo hands it the selected server time zone through TZ (no compose variable needed).
/// </summary>
public sealed class ResticTimeZoneTests
{
    [Theory]
    [InlineData("Europe/Berlin")]
    [InlineData("UTC")]
    public async Task Restic_runs_with_the_server_time_zone(string zone)
    {
        var time = new ServerTimeProvider();
        time.Apply(zone);
        IReadOnlyDictionary<string, string>? captured = null;
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunStreamingAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<Action<string>?>(), true, It.IsAny<CancellationToken>()))
            .Callback<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>?, Action<string>?, bool, CancellationToken>(
                (_, _, env, _, _, _) => captured = env)
            .ReturnsAsync(new ProcessResult(0, "", ""));
        var client = new ResticClient(runner.Object, new ConfigurationBuilder().Build(), time);
        using var target = new ResticTarget("/repo", new Dictionary<string, string> { ["RESTIC_PASSWORD"] = "p" }, [], null);

        await client.UnlockAsync(target, CancellationToken.None);

        Assert.NotNull(captured);
        Assert.Equal(time.LocalTimeZone.Id, captured!["TZ"]);
        Assert.Equal("p", captured["RESTIC_PASSWORD"]);
    }
}
