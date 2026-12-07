using System.Diagnostics;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Services.CloudSync;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Services.Sync;

/// <summary>
/// The recorder must never slow down or fail a sync: recording is a non-blocking write,
/// details are capped or dropped, counters stay exact, writer errors are swallowed.
/// </summary>
public sealed class SyncRunRecorderTests
{
    private static readonly DateTime T = new(2026, 12, 7, 2, 0, 0, DateTimeKind.Utc);
    private readonly InMemorySyncRunStore _store = new();

    private static SyncRun NewRun() => new()
    {
        SyncDefinitionId = Guid.NewGuid(),
        StartedAtUtc = T,
        DisplayName = "Projects",
        LocalPath = "projects"
    };

    private SyncRunRecorder Start(int itemCap = SyncRunRecorder.DefaultItemCap, ILogger? logger = null)
        => new(_store, NewRun(), logger: logger, itemCap: itemCap);

    [Fact]
    public async Task Start_InsertsARunningRow()
    {
        var recorder = Start();
        await recorder.CompleteAsync(SyncRunStatus.Succeeded);

        var started = Assert.Single(_store.StartedRuns);
        Assert.Equal(SyncRunStatus.Running, started.Status);
        Assert.Equal("Projects", started.DisplayName);
    }

    [Theory]
    [InlineData(SyncRunStatus.Succeeded, null)]
    [InlineData(SyncRunStatus.Failed, "connection_failed")]
    [InlineData(SyncRunStatus.Interrupted, null)]
    [InlineData(SyncRunStatus.Cancelled, null)]
    public async Task Complete_WritesFinalStatusAndErrorCode(SyncRunStatus status, string? errorCode)
    {
        var recorder = Start();
        await recorder.CompleteAsync(status, errorCode);

        var completed = Assert.Single(_store.CompletedRuns);
        Assert.Equal(status, completed.Status);
        Assert.Equal(errorCode, completed.ErrorCode);
        Assert.NotNull(completed.FinishedAtUtc);
    }

    [Fact]
    public async Task Changes_AreStoredWithShareRelativePaths_AndCounted()
    {
        var recorder = Start();
        recorder.Created("/projects/new.txt", false, SyncRunDirection.ToRemote, 100, T);
        recorder.Created("projects/dir", true, SyncRunDirection.ToLocal, null, T);
        recorder.Changed("projects/a.txt", SyncRunDirection.ToLocal, 10, T, 20, T.AddMinutes(1));
        recorder.Deleted("projects/gone.txt", false, SyncRunDirection.ToRemote, 5, T);
        await recorder.CompleteAsync(SyncRunStatus.Succeeded);

        Assert.Equal(["projects/a.txt", "projects/dir", "projects/gone.txt", "projects/new.txt"],
            _store.Items.Select(i => i.Path).Order());
        var changed = Assert.Single(_store.Items, i => i.Action == SyncRunAction.Changed);
        Assert.Equal((10L, 20L), (changed.SizeBefore!.Value, changed.SizeAfter!.Value));
        Assert.Equal(T.AddMinutes(1), changed.ModifiedAfterUtc);
        var run = Assert.Single(_store.CompletedRuns);
        Assert.Equal(1, run.CreatedToRemote);
        Assert.Equal(1, run.CreatedToLocal);
        Assert.Equal(1, run.ChangedToLocal);
        Assert.Equal(1, run.DeletedRemote);
        Assert.Equal(100, run.BytesUploaded);
        Assert.Equal(20, run.BytesDownloaded);
        Assert.False(run.ItemsTruncated);
        Assert.All(_store.Items, i => Assert.Equal(run.Id, i.RunId));
    }

    [Fact]
    public async Task Failures_BecomeFailedRows_AndAreCounted()
    {
        var recorder = Start();
        await recorder.CompleteAsync(SyncRunStatus.PartiallyFailed, failures:
        [
            new SyncFailure("projects/a.txt", SyncFailureOperation.Upload, new string('x', 900)),
            new SyncFailure("projects/b", SyncFailureOperation.List, "denied")
        ]);

        var run = Assert.Single(_store.CompletedRuns);
        Assert.Equal(2, run.FailureCount);
        var upload = Assert.Single(_store.Items, i => i.Path == "projects/a.txt");
        Assert.Equal(SyncRunAction.Failed, upload.Action);
        Assert.Equal(SyncFailureOperation.Upload, upload.FailureOperation);
        Assert.Equal(SyncRunDirection.ToRemote, upload.Direction);
        Assert.True(upload.Reason!.Length <= 500);
        Assert.Null(Assert.Single(_store.Items, i => i.Path == "projects/b").Direction);
    }

    [Fact]
    public async Task Failures_PreferTheLocalPath_OverTheRemotePath()
    {
        var recorder = Start();
        await recorder.CompleteAsync(SyncRunStatus.PartiallyFailed, failures:
        [
            new SyncFailure("/cloud/team/x.docx", SyncFailureOperation.Delete, "denied") { LocalPath = "projects/x.docx" }
        ]);

        Assert.Equal("projects/x.docx", Assert.Single(_store.Items).Path);
    }

    [Fact]
    public async Task OverlongPath_IsLeftOut_WithoutLosingTheRestOfTheBatch()
    {
        _store.MaxPathLength = SyncRunRecorder.MaxPathLength;
        string tooLong = "projects/" + new string('d', SyncRunRecorder.MaxPathLength);
        var recorder = Start();
        recorder.Created("projects/a.txt", false, SyncRunDirection.ToRemote, 1, T);
        recorder.Created(tooLong, false, SyncRunDirection.ToRemote, 1, T);
        recorder.Changed(tooLong, SyncRunDirection.ToLocal, 1, T, 2, T);
        recorder.Deleted(tooLong, false, SyncRunDirection.ToLocal, 1, T);
        recorder.Created("projects/b.txt", false, SyncRunDirection.ToRemote, 1, T);
        await recorder.CompleteAsync(SyncRunStatus.PartiallyFailed, failures:
        [
            new SyncFailure(tooLong, SyncFailureOperation.Upload, "denied"),
            new SyncFailure("projects/c.txt", SyncFailureOperation.Upload, "denied")
        ]);

        Assert.Equal(["projects/a.txt", "projects/b.txt", "projects/c.txt"], _store.Items.Select(i => i.Path).Order());
        var run = Assert.Single(_store.CompletedRuns);
        Assert.Equal((3, 1, 1, 2), (run.CreatedToRemote, run.ChangedToLocal, run.DeletedLocal, run.FailureCount));
        Assert.True(run.ItemsTruncated);
    }

    [Fact]
    public async Task Cap_KeepsAtMostTheCapInDetails_CountersStayExact()
    {
        var recorder = Start(itemCap: 20_000);
        for (int i = 0; i < 25_000; i++)
            recorder.Created($"projects/f{i}", false, SyncRunDirection.ToRemote, 1, T);
        await recorder.CompleteAsync(SyncRunStatus.Succeeded);

        Assert.Equal(20_000, _store.Items.Count);
        var run = Assert.Single(_store.CompletedRuns);
        Assert.Equal(25_000, run.CreatedToRemote);
        Assert.Equal(25_000, run.BytesUploaded);
        Assert.True(run.ItemsTruncated);
    }

    [Fact]
    public async Task SlowDatabase_NeverBlocksRecording_BuffersUpToTheCap_KeepsCounters()
    {
        _store.ItemGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = Start();

        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 25_000; i++)
            recorder.Created($"projects/f{i}", false, SyncRunDirection.ToLocal, 1, T);
        Task completion = recorder.CompleteAsync(SyncRunStatus.Succeeded);
        watch.Stop();

        // Recording and ending the run return at once although no row could be written yet.
        Assert.False(completion.IsCompleted);
        Assert.True(watch.ElapsedMilliseconds < 2_000, $"recording took {watch.ElapsedMilliseconds} ms");

        _store.ItemGate.SetResult();
        await completion;
        Assert.Equal(SyncRunRecorder.DefaultItemCap, _store.Items.Count);
        var run = Assert.Single(_store.CompletedRuns);
        Assert.Equal(25_000, run.CreatedToLocal);
        Assert.True(run.ItemsTruncated);
    }

    [Fact]
    public async Task WriterFailure_IsLoggedAndSwallowed_FinalRowStillWritten()
    {
        _store.FailItems = true;
        var logger = new ListLogger();
        var recorder = Start(logger: logger);
        recorder.Created("projects/a", false, SyncRunDirection.ToRemote, 1, T);

        await recorder.CompleteAsync(SyncRunStatus.Succeeded);

        var run = Assert.Single(_store.CompletedRuns);
        Assert.Equal(SyncRunStatus.Succeeded, run.Status);
        Assert.Equal(1, run.CreatedToRemote);
        Assert.True(run.ItemsTruncated);
        Assert.Contains(logger.Levels, level => level == LogLevel.Warning);
    }

    [Fact]
    public async Task StartInsertFailure_DoesNotThrow_AndCompletionStillUpserts()
    {
        _store.FailStart = true;
        var recorder = Start(logger: new ListLogger());
        recorder.Created("projects/a", false, SyncRunDirection.ToRemote, 1, T);

        await recorder.CompleteAsync(SyncRunStatus.Succeeded);

        Assert.Equal(SyncRunStatus.Succeeded, Assert.Single(_store.CompletedRuns).Status);
    }

    [Fact]
    public async Task Moves_ArePairedAfterTheRun_CountersAdjusted_TransferredBytesKept()
    {
        var recorder = Start();
        recorder.Deleted("projects/old.txt", false, SyncRunDirection.ToRemote, 5, T);
        recorder.Created("projects/new.txt", false, SyncRunDirection.ToRemote, 5, T);
        await recorder.CompleteAsync(SyncRunStatus.Succeeded);

        var moved = Assert.Single(_store.Items);
        Assert.Equal((SyncRunAction.Moved, "projects/old.txt"), (moved.Action, moved.OldPath));
        var run = Assert.Single(_store.CompletedRuns);
        Assert.Equal((0, 0, 1), (run.CreatedToRemote, run.DeletedRemote, run.MovedGuessed));
        // The engine re-uploaded the file: the transfer really happened.
        Assert.Equal(5, run.BytesUploaded);
    }

    [Fact]
    public async Task RecordingAfterCompletion_IsIgnored()
    {
        var recorder = Start();
        await recorder.CompleteAsync(SyncRunStatus.Succeeded);

        recorder.Created("projects/late", false, SyncRunDirection.ToRemote, 1, T);

        Assert.Empty(_store.Items);
    }

    private sealed class ListLogger : ILogger
    {
        public List<LogLevel> Levels { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Levels)
                Levels.Add(logLevel);
        }
    }
}
