using Kaimo_File_Server.Core.Services.ExternalStorage;
using Xunit;
using Kaimo_File_Server.Infrastructure.ExternalStorage.Ssh;

namespace Kaimo_File_Server.Infrastructure.Tests.ExternalStorage.Ssh;

/// <summary>
/// Unless noted otherwise, the sample lines are verbatim rsync 3.2 output of
/// <c>--itemize-changes --info=progress2 --no-h --8-bit-output</c> (split at <c>\r</c> and <c>\n</c>).
/// </summary>
public sealed class RsyncProgressTrackerTests
{
    [Fact]
    public void InFlightLine_ReportsBytesRateAndPercentWithoutFinalTotal()
    {
        var progress = new RsyncProgressTracker().Accept("        1081344  30% 1001.96kB/s    0:00:02  ");

        Assert.NotNull(progress);
        Assert.Equal(1081344, progress.BytesTransferred);
        Assert.Equal(30, progress.Percent);
        Assert.Equal((long)(1001.96 * 1024), progress.BytesPerSecond);
        Assert.Equal(0, progress.FilesTransferred);
        Assert.Null(progress.ItemsTotal);
        Assert.False(progress.TotalIsFinal);
        Assert.Null(progress.Remaining);
    }

    [Fact]
    public void FileCompletionLine_ReportsTransferredFilesAndCheckedItems()
    {
        var progress = new RsyncProgressTracker().Accept(
            "        3000000  83%    1.01MB/s    0:00:02 (xfr#1, to-chk=5/7)");

        Assert.NotNull(progress);
        Assert.Equal(1, progress.FilesTransferred);
        Assert.Equal(2, progress.ItemsChecked);
        Assert.Equal(7, progress.ItemsTotal);
        Assert.True(progress.TotalIsFinal);
        Assert.Equal(83, progress.Percent);
        Assert.Equal((long)(1.01 * 1024 * 1024), progress.BytesPerSecond);
    }

    /// <summary>rsync 3.5 (Ubuntu 26.04) appends the unit to the byte count and no longer scales the rate.</summary>
    [Theory]
    [InlineData("        4292608B  28% 4103892B/s    0:00:02  ", 4292608, 28, 4103892, 0)]
    [InlineData("       10000000B  66% 4161683B/s    0:00:02 (xfr#2, to-chk=1/4)", 10000000, 75, 4161683, 2)]
    public void Rsync35Line_WithUnitOnTheByteCount_IsRecognised(
        string line, long bytes, int percent, long bytesPerSecond, int files)
    {
        var progress = new RsyncProgressTracker().Accept(line);

        Assert.NotNull(progress);
        Assert.Equal(bytes, progress.BytesTransferred);
        Assert.Equal(percent, progress.Percent);
        Assert.Equal(bytesPerSecond, progress.BytesPerSecond);
        Assert.Equal(files, progress.FilesTransferred);
    }

    [Fact]
    public void IncrementalRecursion_MarksTheTotalAsProvisionalAndHasNoRemainingTime()
    {
        var progress = new RsyncProgressTracker().Accept(
            "              6   0%    2.93kB/s    0:00:00 (xfr#2, ir-chk=1052/1096)");

        Assert.NotNull(progress);
        Assert.False(progress.TotalIsFinal);
        Assert.Equal(44, progress.ItemsChecked);
        Assert.Equal(1096, progress.ItemsTotal);
        Assert.Null(progress.Remaining);
    }

    [Fact]
    public void ConvergedTree_AdvancesByCheckedItemsWhenNoBytesMove()
    {
        var progress = new RsyncProgressTracker().Accept(
            "              0   0%    0.00kB/s    0:00:00 (xfr#0, to-chk=31/1282)");

        Assert.NotNull(progress);
        Assert.Equal(1251 * 100 / 1282, progress.Percent);
    }

    [Fact]
    public void Percent_NeverMovesBackwards()
    {
        var tracker = new RsyncProgressTracker();
        tracker.Accept("        3000000  83%    1.01MB/s    0:00:02 (xfr#1, to-chk=5/7)");

        var progress = tracker.Accept("        3000100  30%    1.01MB/s    0:00:02 (xfr#2, to-chk=4/7)");

        Assert.Equal(83, progress!.Percent);
    }

    [Fact]
    public void IncrementalRecursion_HoldsThePercentWhileTheTotalIsProvisional()
    {
        // The first directory alone must not latch the bar near the end of a large tree.
        var tracker = new RsyncProgressTracker();

        var progress = tracker.Accept("        3000000  83%    1.01MB/s    0:00:02 (xfr#1, ir-chk=1/7)");

        Assert.Equal(0, progress!.Percent);
    }

    [Fact]
    public void IncrementalRecursion_HoldsBytesOnlyLinesBeforeTheFirstFileCompletes()
    {
        var tracker = new RsyncProgressTracker();
        Assert.Null(tracker.Accept("receiving incremental file list"));

        var progress = tracker.Accept("        1081344  95% 1001.96kB/s    0:00:02  ");

        Assert.Equal(0, progress!.Percent);
    }

    [Fact]
    public void IncrementalRecursion_AdvancesOnceTheTotalIsFinal()
    {
        var tracker = new RsyncProgressTracker();
        tracker.Accept("        3000000  83%    1.01MB/s    0:00:02 (xfr#1, ir-chk=1/7)");

        var progress = tracker.Accept("        3000100  40%    1.01MB/s    0:00:02 (xfr#3, to-chk=500/1000)");

        Assert.Equal(50, progress!.Percent);
    }

    [Fact]
    public void Percent_StaysBelowCompleteUntilTheProcessHasExited()
    {
        var progress = new RsyncProgressTracker().Accept(
            "        3600003 100% 1010.92kB/s    0:00:03 (xfr#5, to-chk=0/7)");

        Assert.Equal(99, progress!.Percent);
    }

    [Fact]
    public void Remaining_IsEstimatedFromTransferredBytesPercentAndRate()
    {
        var progress = new RsyncProgressTracker().Accept(
            "          10240  50%    1.00kB/s    0:00:10 (xfr#1, to-chk=1/2)");

        Assert.Equal(TimeSpan.FromSeconds(10), progress!.Remaining);
    }

    [Fact]
    public void Remaining_UnderASecondIsNotShown()
    {
        // Seen live: the last bytes done while hundreds of small files still follow.
        var progress = new RsyncProgressTracker().Accept(
            "       59980000  99%    1.85MB/s    0:00:30 (xfr#24, to-chk=278/304)");

        Assert.Null(progress!.Remaining);
    }

    [Fact]
    public void Remaining_IsUnknownWithoutRate()
    {
        var progress = new RsyncProgressTracker().Accept(
            "          10240  50%    0.00kB/s    0:00:10 (xfr#1, to-chk=1/2)");

        Assert.Null(progress!.Remaining);
    }

    [Fact]
    public void Rate_AcceptsADecimalComma()
    {
        var progress = new RsyncProgressTracker().Accept("        1081344  30% 1001,96kB/s    0:00:02  ");

        Assert.Equal((long)(1001.96 * 1024), progress!.BytesPerSecond);
    }

    [Theory]
    [InlineData(">f+++++++++ sub/ümlaut name.txt", "sub/ümlaut name.txt")]
    [InlineData(">f.st...... report.pdf", "report.pdf")]
    [InlineData("<f+++++++++ pushed/file.txt", "pushed/file.txt")]
    public void TransferredFileLine_BecomesTheCurrentPath(string line, string expected)
    {
        var tracker = new RsyncProgressTracker();

        var progress = tracker.Accept(line);

        Assert.Equal(expected, progress!.CurrentPath);
    }

    [Fact]
    public void CurrentPath_IsCarriedIntoFollowingProgressLines()
    {
        var tracker = new RsyncProgressTracker();
        tracker.Accept(">f+++++++++ big.bin");

        var progress = tracker.Accept("          32768   0%    0.00kB/s    0:00:00  ");

        Assert.Equal("big.bin", progress!.CurrentPath);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\r")]
    [InlineData("receiving incremental file list")]
    [InlineData("sending incremental file list")]
    [InlineData("cd+++++++++ sub/")]
    [InlineData(".d..t...... sub/")]
    [InlineData("*deleting   gone.txt")]
    [InlineData("12 garbage 34")]
    public void OtherLines_ChangeNothing(string line)
    {
        var tracker = new RsyncProgressTracker();

        Assert.Null(tracker.Accept(line));
    }

    [Fact]
    public void TransferArguments_RequestLiveProgressAndUnescapedNames()
    {
        var arguments = RsyncProcessRunner.BuildTransferArguments(
            new OptimizedSyncRequest("/data/docs", "projects", "/nightly", OptimizedSyncDirection.Pull));

        Assert.Contains("--itemize-changes", arguments);
        Assert.Contains("--info=progress2", arguments);
        // Byte counts without digit separators, whatever the locale.
        Assert.Contains("--no-human-readable", arguments);
        Assert.Contains("--outbuf=L", arguments);
        // In the C locale -8 still escapes bytes 0x80-0x9F ("Ü" = C3 9C printed as "\303\#234"),
        // which leaves a lone C3 that UTF-8 decoding cannot recover. Without it every
        // non-ASCII byte is escaped and UnescapeName restores the name exactly.
        Assert.DoesNotContain("--8-bit-output", arguments);
    }

    [Theory]
    // Verbatim from rsync 3.2.8 in the web container (C locale, no -8).
    [InlineData(@"sub/\#303\#234bersicht gr\#303\#266\#303\#237e.txt", "sub/Übersicht größe.txt")]
    // A UTF-8 locale prints printable characters raw and escapes only the rest.
    [InlineData(@"über\#303\#234", "überÜ")]
    // rsync escapes the backslash of a literal "\#" in a name.
    [InlineData(@"a\#134#b.txt", @"a\#b.txt")]
    [InlineData(@"plain\name.txt", @"plain\name.txt")]
    [InlineData(@"short\#12", @"short\#12")]
    [InlineData(@"not\#999octal", @"not\#999octal")]
    public void UnescapeName_RestoresTheBytesRsyncEscaped(string printed, string expected)
        => Assert.Equal(expected, RsyncProcessRunner.UnescapeName(printed));

    [Fact]
    public void EscapedTransferLine_NamesTheRealFile()
    {
        var progress = new RsyncProgressTracker().Accept(@">f+++++++++ sub/\#303\#234bersicht.txt");

        Assert.Equal("sub/Übersicht.txt", progress!.CurrentPath);
    }

    [Fact]
    public void ProgressLineReader_PassesTheFirstSnapshotOnAndThenAFewPerSecond()
    {
        var reports = new List<OptimizedSyncProgress>();
        long now = 5_000;
        var read = RsyncProcessRunner.ProgressLineReader(reports.Add, () => now)!;

        read(">f+++++++++ a.txt");
        now += 100;
        read(">f+++++++++ b.txt");
        read("receiving incremental file list");
        now += 200;
        read(">f+++++++++ c.txt");

        Assert.Equal(["a.txt", "c.txt"], reports.Select(report => report.CurrentPath));
    }

    [Fact]
    public void ProgressLineReader_SwallowsAFailingSinkAndStopsCallingIt()
    {
        // The reader runs inside the stdout drain: a throw there would stop draining and stall rsync.
        int calls = 0;
        long now = 0;
        var read = RsyncProcessRunner.ProgressLineReader(
            _ => { calls++; throw new InvalidOperationException("circuit gone"); },
            () => now += 1_000)!;

        Exception? error = Record.Exception(() =>
        {
            read(">f+++++++++ a.txt");
            read(">f+++++++++ b.txt");
        });

        Assert.Null(error);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RunAsync_Cancelled_ReportsNoLinesAfterItHasThrown()
    {
        // All lines arrive in one write, so the reader holds them buffered when the token fires.
        string listing = Path.Combine(Path.GetTempPath(), $"kaimo-rsync-lines-{Guid.NewGuid():N}.txt");
        await File.WriteAllLinesAsync(listing, Enumerable.Range(1, 40).Select(index => $"line{index}"));
        (string file, string[] arguments) = OperatingSystem.IsWindows()
            // ArgumentList's \" escaping is not understood by cmd; the temp path has no spaces.
            ? ("cmd.exe", new[] { "/c", $"type {listing} & ping -n 30 127.0.0.1 >nul" })
            : ("/bin/sh", new[] { "-c", $"cat '{listing}'; sleep 30" });
        using var cancellation = new CancellationTokenSource();
        int calls = 0;
        void OnLine(string line)
        {
            if (line == "line1")
                cancellation.Cancel();
            Thread.Sleep(20);
            Interlocked.Increment(ref calls);
        }

        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RsyncProcessRunner.RunAsync(
                file, arguments, cancellation.Token, throwOnFailure: false, OnLine));
            int atReturn = Volatile.Read(ref calls);
            await Task.Delay(400);

            Assert.Equal(atReturn, Volatile.Read(ref calls));
        }
        finally
        {
            File.Delete(listing);
        }
    }

    [Fact]
    public void ProgressLineReader_IsAbsentWithoutASink()
        => Assert.Null(RsyncProcessRunner.ProgressLineReader(null, () => 0));

    [Fact]
    public void ImpossibleCounters_AreIgnoredInsteadOfThrowing()
    {
        var tracker = new RsyncProgressTracker();

        var progress = tracker.Accept(
            "  99999999999999999999  30%    1.00kB/s    0:00:02 (xfr#1, to-chk=9/7)");

        Assert.Null(progress);
    }
}
