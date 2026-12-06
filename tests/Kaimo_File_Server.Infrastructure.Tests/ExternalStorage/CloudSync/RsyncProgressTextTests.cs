using System.Globalization;
using Kaimo_File_Server.Core.Services.ExternalStorage;
using Xunit;
using Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;

namespace Kaimo_File_Server.Infrastructure.Tests.ExternalStorage.CloudSync;

public sealed class RsyncProgressTextTests : IDisposable
{
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
    private readonly CultureInfo _uiCulture = CultureInfo.CurrentUICulture;

    public RsyncProgressTextTests()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
    }

    public void Dispose()
    {
        CultureInfo.CurrentCulture = _culture;
        CultureInfo.CurrentUICulture = _uiCulture;
    }

    private static OptimizedSyncProgress Progress(
        string? path = null, int transferred = 0, int checkedItems = 0, int? total = null,
        bool final = false, long bytes = 0, long rate = 0, TimeSpan? remaining = null)
        => new(bytes, 0, rate, remaining, transferred, checkedItems, total, final, path);

    [Fact]
    public void BeforeAnyTransfer_ShowsTheComparisonWithCheckedItems()
        => Assert.Equal(
            "Comparing files… Checked: 1,251 of 1,282",
            RsyncProgressText.Format(Progress(checkedItems: 1251, total: 1282, final: true), OptimizedSyncDirection.Pull));

    [Fact]
    public void WithoutAnyCounter_ShowsThePlainComparison()
        => Assert.Equal(
            "Comparing files…",
            RsyncProgressText.Format(Progress(), OptimizedSyncDirection.Pull));

    [Fact]
    public void Pull_ShowsCurrentFileCountersSizeRateAndRemainingTime()
        => Assert.Equal(
            "Downloading sub/a.txt\n5 of 7 checked · 3 transferred · 3.4 MB · 1 MB/s · about 0:00:12 left",
            RsyncProgressText.Format(
                Progress("sub/a.txt", 3, 5, 7, true, 3_565_158, 1_048_576, TimeSpan.FromSeconds(12)),
                OptimizedSyncDirection.Pull));

    [Fact]
    public void Push_WithProvisionalTotal_MarksTheTotalAndOmitsTheRemainingTime()
        => Assert.Equal(
            "Uploading a.txt\n44 of ~1,096 checked · 2 transferred · 6 B · 2.9 KB/s",
            RsyncProgressText.Format(
                Progress("a.txt", 2, 44, 1096, false, 6, 3000),
                OptimizedSyncDirection.Push));

    [Fact]
    public void FirstFileInFlight_WithoutCounters_ShowsOnlySizeAndRate()
        => Assert.Equal(
            "Downloading big.bin\n2.1 MB · 1.9 MB/s",
            RsyncProgressText.Format(
                Progress("big.bin", bytes: 2_202_009, rate: 1_992_294),
                OptimizedSyncDirection.Pull));

    [Fact]
    public void LongPaths_KeepTheirEnd()
    {
        string path = string.Join('/', Enumerable.Repeat("folder", 20)) + "/report.pdf";

        string text = RsyncProgressText.Format(Progress(path, 1, 1, 2, true), OptimizedSyncDirection.Pull);

        Assert.Contains("…", text);
        Assert.Contains("/report.pdf\n", text);
        Assert.DoesNotContain(path, text);
    }

    [Fact]
    public void LongRemainingTimes_CountHoursBeyondADay()
        => Assert.EndsWith(
            "about 27:03:04 left",
            RsyncProgressText.Format(
                Progress("a", 1, 1, 2, true, 1, 1, new TimeSpan(1, 3, 3, 4)),
                OptimizedSyncDirection.Pull));
}
