using Kaimo_File_Server.Core.Logging;
using Kaimo_File_Server.Core.Services.DataServices;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Infrastructure.Logging;
using Kaimo_File_Server.SmbBridge.Grpc;
using Kaimo_File_Server.SmbBridge.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.SmbBridge.Tests.Services;

/// <summary>
/// Runtime information exchanged on every config pull: the Samba container reports the running
/// Samba version (shown on the file services tab), and the bridge hands out the latest
/// "reset client caches" request so sync-config.sh can disconnect all SMB sessions once.
/// </summary>
public class SmbRuntimeReportTests
{
    [Fact]
    public async Task GetProtocolSettings_StoresTheReportedSambaVersion()
    {
        var config = SmbProtocolSettingsTransportTests.Config();

        await CallAsync(config, "4.24.9");

        config.Verify(c => c.SetAsync(SmbConfigKeys.SambaVersionKey, "4.24.9"), Times.Once);
    }

    [Fact]
    public async Task GetProtocolSettings_DoesNotRewriteAnUnchangedSambaVersion()
    {
        // The config sync pulls every few seconds; an unchanged value must not cost a DB write.
        var config = SmbProtocolSettingsTransportTests.Config();
        config.Setup(c => c.GetFreshAsync(SmbConfigKeys.SambaVersionKey, It.IsAny<string>())).ReturnsAsync("4.24.9");

        await CallAsync(config, "4.24.9");

        config.Verify(c => c.SetAsync(SmbConfigKeys.SambaVersionKey, It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task GetProtocolSettings_TrimsTheReportedSambaVersion()
    {
        var config = SmbProtocolSettingsTransportTests.Config();

        await CallAsync(config, "  4.24.9-Kaimo ");

        config.Verify(c => c.SetAsync(SmbConfigKeys.SambaVersionKey, "4.24.9-Kaimo"), Times.Once);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("4.24.9\nforged")]
    [InlineData("4.24.9<script>")]
    public async Task GetProtocolSettings_IgnoresAMissingOrInvalidSambaVersion(string reported)
    {
        var config = SmbProtocolSettingsTransportTests.Config();

        var reply = await CallAsync(config, reported);

        Assert.Equal("SMB2_02", reply.MinProtocol);
        config.Verify(c => c.SetAsync(SmbConfigKeys.SambaVersionKey, It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task GetProtocolSettings_IgnoresAnOverlongSambaVersion()
    {
        var config = SmbProtocolSettingsTransportTests.Config();

        await CallAsync(config, new string('4', 65));

        config.Verify(c => c.SetAsync(SmbConfigKeys.SambaVersionKey, It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task GetProtocolSettings_AFailedVersionWriteStillDeliversTheSettings()
    {
        // The version is informational; it must never block the protocol settings.
        var config = SmbProtocolSettingsTransportTests.Config();
        config.Setup(c => c.SetAsync(SmbConfigKeys.SambaVersionKey, It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("database down"));

        var reply = await CallAsync(config, "4.24.9");

        Assert.Equal("SMB3_11", reply.MaxProtocol);
    }

    [Fact]
    public async Task GetProtocolSettings_SendsTheLatestCacheResetRequest()
    {
        var config = SmbProtocolSettingsTransportTests.Config();
        config.Setup(c => c.GetFreshAsync(SmbConfigKeys.CacheResetRequestedAtKey, It.IsAny<long>()))
            .ReturnsAsync(1793474721584L);

        var reply = await CallAsync(config, "");

        Assert.Equal(1793474721584L, reply.CacheResetRequestedAt);
    }

    [Fact]
    public async Task GetProtocolSettings_WithoutCacheResetRequestSendsZero()
    {
        var reply = await CallAsync(SmbProtocolSettingsTransportTests.Config(), "");

        Assert.True(reply.HasCacheResetRequestedAt);
        Assert.Equal(0L, reply.CacheResetRequestedAt);
    }

    [Fact]
    public async Task GetProtocolSettings_UnreadableCacheResetRequestStillDeliversTheSettings()
    {
        // An unreadable request must neither block the protocol settings nor read as "no request":
        // the field stays unset, so sync-config.sh keeps its applied state and skips the reset.
        var config = SmbProtocolSettingsTransportTests.Config();
        config.Setup(c => c.GetFreshAsync(SmbConfigKeys.CacheResetRequestedAtKey, It.IsAny<long>()))
            .ThrowsAsync(new InvalidOperationException("corrupt value"));

        var reply = await CallAsync(config, "");

        Assert.Equal("SMB3_11", reply.MaxProtocol);
        Assert.False(reply.HasCacheResetRequestedAt);
    }

    [Fact]
    public async Task GetProtocolSettings_RemembersTheStoredVersionAcrossPulls()
    {
        // The config sync pulls every few seconds; once stored, an unchanged version costs no DB access.
        var config = SmbProtocolSettingsTransportTests.Config();
        var cache = new ReportedSambaVersionCache();

        await CallAsync(config, "4.24.9", cache);
        await CallAsync(config, "4.24.9", cache);

        config.Verify(c => c.GetFreshAsync(SmbConfigKeys.SambaVersionKey, It.IsAny<string>()), Times.Once);
        config.Verify(c => c.SetAsync(SmbConfigKeys.SambaVersionKey, "4.24.9"), Times.Once);
    }

    [Fact]
    public async Task GetProtocolSettings_StoresAChangedVersionDespiteTheCache()
    {
        var config = SmbProtocolSettingsTransportTests.Config();
        var cache = new ReportedSambaVersionCache();

        await CallAsync(config, "4.24.9", cache);
        await CallAsync(config, "4.25.0", cache);

        config.Verify(c => c.SetAsync(SmbConfigKeys.SambaVersionKey, "4.25.0"), Times.Once);
    }

    [Fact]
    public async Task GetProtocolSettings_RetriesAFailedVersionWriteOnTheNextPull()
    {
        var config = SmbProtocolSettingsTransportTests.Config();
        var cache = new ReportedSambaVersionCache();
        config.SetupSequence(c => c.SetAsync(SmbConfigKeys.SambaVersionKey, It.IsAny<string>()))
            .ThrowsAsync(new InvalidOperationException("database down"))
            .Returns(Task.CompletedTask);

        await CallAsync(config, "4.24.9", cache);
        await CallAsync(config, "4.24.9", cache);

        config.Verify(c => c.SetAsync(SmbConfigKeys.SambaVersionKey, "4.24.9"), Times.Exactly(2));
    }

    [Fact]
    public async Task GetProtocolSettings_NegativeCacheResetRequestIsSentAsZero()
    {
        // sync-config.sh rejects negative values, which would fail every config cycle.
        var config = SmbProtocolSettingsTransportTests.Config();
        config.Setup(c => c.GetFreshAsync(SmbConfigKeys.CacheResetRequestedAtKey, It.IsAny<long>()))
            .ReturnsAsync(-5L);

        var reply = await CallAsync(config, "");

        Assert.Equal(0L, reply.CacheResetRequestedAt);
    }

    private static Task<ProtocolSettingsReply> CallAsync(
        Mock<IConfigRepository> config, string sambaVersion, ReportedSambaVersionCache? cache = null)
    {
        var smb = new Mock<ISmbConfigStore>();
        smb.Setup(s => s.GetProtocolSettingsAsync()).ReturnsAsync(new SmbProtocolSettings());
        smb.Setup(s => s.IsSmbEnabledAsync()).ReturnsAsync(true);
        var logging = new Mock<ILoggingConfigStore>();
        logging.Setup(l => l.GetLevelAsync()).ReturnsAsync(LoggingConfigKeys.DefaultLevel);
        var sut = new ConfigGrpcService(
            smb.Object, config.Object, logging.Object, new LoggingLevelConfigurationSource(),
            NullLogger<ConfigGrpcService>.Instance, cache);
        return sut.GetProtocolSettings(new GetProtocolSettingsRequest { SambaVersion = sambaVersion }, null!);
    }
}
