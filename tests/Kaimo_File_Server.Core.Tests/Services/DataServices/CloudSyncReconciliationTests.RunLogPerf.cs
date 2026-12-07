using System.Diagnostics;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Core.Tests.Services.Sync;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Services.DataServices;

// Performance acceptance of the run log (plan: ≤ 2 % runtime difference). Engine-only and
// in-memory on both sides, so nothing hides the recording cost behind network or disk time:
// a worst case for the relative overhead. Opt-in, it takes about a minute:
//   KAIMO_PERF_OUT=<file> dotnet test --filter RunLog_Perf
public sealed partial class CloudSyncReconciliationTests
{
    [Fact]
    public async Task RunLog_Perf_RecordingAddsAtMostTwoPercent()
    {
        string? output = Environment.GetEnvironmentVariable("KAIMO_PERF_OUT");
        if (string.IsNullOrEmpty(output))
            return;

        const int folders = 100, filesPerSide = 3_000, rounds = 41;
        async Task<double> RunAsync(bool record)
        {
            var remote = new InMemoryRemote();
            var local = new InMemoryFileService();
            for (int d = 0; d < folders; d++)
            {
                remote.PutDir($"r{d}");
                local.PutDir($"l{d}");
            }
            for (int i = 0; i < filesPerSide; i++)
            {
                remote.PutFile($"r{i % folders}/f{i}.txt", "remote content", Time(10));
                local.PutFile($"l{i % folders}/f{i}.txt", "local content", Time(10));
            }

            var recorder = record
                ? new SyncRunRecorder(new InMemorySyncRunStore(), new SyncRun { SyncDefinitionId = Guid.NewGuid() })
                : null;
            var options = new CloudSyncTransferOptions(new CloudSyncAdvancedSettings()) { Recorder = recorder };
            var watch = Stopwatch.StartNew();
            await ((ICloudConnection)remote).SyncAsync(local, User, RemoteRoot, LocalRoot, SyncMode.TwoWay, options, null);
            watch.Stop();
            // Completing (draining the writer) runs after the sync returned, as in the service.
            if (recorder is not null)
                await recorder.CompleteAsync(SyncRunStatus.Succeeded);
            return watch.Elapsed.TotalMilliseconds;
        }

        for (int i = 0; i < 3; i++)
        {
            await RunAsync(false);
            await RunAsync(true);
        }
        var off = new List<double>();
        var on = new List<double>();
        for (int i = 0; i < rounds; i++)
        {
            // Alternate the order so drift (JIT, GC, thermal) hits both sides alike.
            if (i % 2 == 0) { off.Add(await RunAsync(false)); on.Add(await RunAsync(true)); }
            else { on.Add(await RunAsync(true)); off.Add(await RunAsync(false)); }
        }

        static double Median(IEnumerable<double> values) { var sorted = values.Order().ToArray(); return sorted[sorted.Length / 2]; }
        // Median of the per-round ratios: each pair ran back to back, so slow drift cancels out.
        double ratio = Median(on.Zip(off, (a, b) => a / b));
        await File.WriteAllTextAsync(output,
            $"entries/run={2 * filesPerSide + 2 * folders} rounds={rounds}{Environment.NewLine}" +
            $"median off={Median(off):F1} ms on={Median(on):F1} ms{Environment.NewLine}" +
            $"median of paired ratios: diff={(ratio - 1) * 100:F2} %{Environment.NewLine}");
        Assert.True(ratio <= 1.02, $"Recording adds {(ratio - 1) * 100:F2} % runtime.");
    }
}
