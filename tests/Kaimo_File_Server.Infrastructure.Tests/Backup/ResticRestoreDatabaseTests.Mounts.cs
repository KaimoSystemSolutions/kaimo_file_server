using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Backup;
using Kaimo_File_Server.Core.Security.Credentials;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Core.Services.Versioning;
using Kaimo_File_Server.Infrastructure.Backup;
using Kaimo_File_Server.Infrastructure.Backup.Restic;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.Backup;

/// <summary>
/// A whole restore run into a share that hosts a virtual-share mount, with a stand-in for the
/// restic process: the executor must hand the live mount paths to the merge.
/// </summary>
public sealed partial class ResticRestoreDatabaseTests
{
    private const string MountedFolder = "Team/Cloud";
    private readonly CapturingAuditLog _audit = new();

    /// <summary>Stages Team/new.txt and Team/Cloud/remote.txt on restore and serves the manifest on dump.</summary>
    private sealed class StagingRunner(string manifest, int manyFiles = 0) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            IReadOnlyDictionary<string, string>? environment = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ProcessResult> RunStreamingAsync(string fileName, IReadOnlyList<string> arguments,
            IReadOnlyDictionary<string, string>? environment, Action<string>? onStdoutLine, bool clearEnvironment,
            CancellationToken cancellationToken = default)
        {
            if (arguments.Contains("restore"))
            {
                var target = arguments[arguments.ToList().IndexOf("--target") + 1];
                Directory.CreateDirectory(Path.Combine(target, "Team", "Cloud"));
                File.WriteAllText(Path.Combine(target, "Team", "new.txt"), "backup");
                File.WriteAllText(Path.Combine(target, "Team", "Cloud", "remote.txt"), "backup");
                for (var i = 0; i < manyFiles; i++)
                    File.WriteAllText(Path.Combine(target, "Team", $"many{i}.txt"), "");
            }
            return Task.FromResult(new ProcessResult(0, "", ""));
        }

        public async Task<ProcessResult> RunToStreamAsync(string fileName, IReadOnlyList<string> arguments,
            IReadOnlyDictionary<string, string>? environment, Stream stdoutTarget, bool clearEnvironment,
            CancellationToken cancellationToken = default)
        {
            await stdoutTarget.WriteAsync(System.Text.Encoding.UTF8.GetBytes(manifest), cancellationToken);
            return new ProcessResult(0, "", "");
        }
    }

    private sealed record MountRestoreFixture(
        BackupRestoreExecutor Executor, ShareLockManager Locks, Mock<ICloudAccessMountGuard> Guard,
        ShareDefinition Share, Guid RunId, string ShareRoot);

    private async Task<MountRestoreFixture> MountRestoreFixtureAsync(IFileVersionService? versions = null, int manyFiles = 0)
    {
        var shareRoot = Path.Combine(_root, "share");
        var repoPath = Path.Combine(_root, "repo");
        Directory.CreateDirectory(Path.Combine(shareRoot, "Team"));
        Directory.CreateDirectory(repoPath);

        var share = new ShareDefinition("projects", shareRoot);
        var repo = new BackupRepository
        {
            Name = "NAS",
            Backend = BackupBackend.Local,
            State = BackupRepositoryState.Active,
            SettingsJson = new ResticRepositorySettings { Path = repoPath }.Serialize(),
            EncryptedPassword = "protected",
        };
        var request = new BackupRestoreRequest(repo.Id, "snap", share.Id, "", ["Team"],
            BackupRestoreMode.InPlace, BackupRestoreConflict.Overwrite, RestorePermissions: true);
        var run = new BackupRun
        {
            RepositoryId = repo.Id,
            Type = BackupRunType.Restore,
            ActorUserId = _user.Id,
            DetailsJson = new BackupRestoreDetails(request).Serialize(),
        };
        await using (var db = NewContext())
        {
            db.Users.Add(_user);
            db.ShareDefinitions.Add(share);
            db.BackupRepositories.Add(repo);
            db.BackupSnapshots.Add(new BackupSnapshot
            {
                RepositoryId = repo.Id,
                SnapshotId = "snap",
                Kind = BackupSnapshotKind.Share,
                ShareId = share.Id,
                TimeUtc = new DateTime(2026, 10, 9, 0, 0, 0, DateTimeKind.Utc),
                PathsJson = "[\"/data/share\",\"/meta/share-x/kaimo-acl-manifest.json\"]",
            });
            db.BackupRuns.Add(run);
            await db.SaveChangesAsync();
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Backup:Restic:LocalRoots"] = _root,
            ["Backup:Restic:CacheDirectory"] = Path.Combine(_root, "cache"),
            ["Backup:Restic:TempDirectory"] = Path.Combine(_root, "tmp"),
            ["Backup:Restic:RestoreDirectory"] = Path.Combine(_root, "restic-restore"),
        }).Build();
        var vault = new Mock<ICredentialVault>();
        vault.Setup(v => v.Unprotect<string>(It.IsAny<string>(), It.IsAny<CredentialContext>())).Returns("pw");
        var manifest = $$"""
            {"formatVersion":1,"entries":[
              {"path":"Team/new.txt","isDirectory":false,"ownerId":"{{_user.Id}}","ownerName":"alice","acl":[]},
              {"path":"{{MountedFolder}}","isDirectory":true,"ownerId":"{{_user.Id}}","ownerName":"alice","acl":[]}]}
            """;
        var locks = new ShareLockManager();
        var guard = new Mock<ICloudAccessMountGuard>();
        var executor = new BackupRestoreExecutor(DbFactory, new ResticTargetResolver(DbFactory, vault.Object, config),
            new ResticClient(new StagingRunner(manifest, manyFiles), config), versions ?? Mock.Of<IFileVersionService>(), Mock.Of<IFileChangeLog>(),
            locks, config, TimeProvider.System, NullLogger<BackupRestoreExecutor>.Instance, guard.Object, _audit);
        return new MountRestoreFixture(executor, locks, guard, share, run.Id, shareRoot);
    }

    private async Task<(BackupRun Run, BackupRestoreOutcome? Result)> ExecuteAsync(MountRestoreFixture fixture)
    {
        await fixture.Executor.ExecuteAsync(fixture.RunId, (_, _) => { }, CancellationToken.None);
        await using var db = NewContext();
        var run = await db.BackupRuns.AsNoTracking().SingleAsync(r => r.Id == fixture.RunId);
        return (run, BackupRestoreDetails.TryParse(run.DetailsJson)?.Result);
    }

    [Fact]
    public async Task RestoreRun_LeavesANestedMountAlone_AndReportsItAsSkipped()
    {
        var fixture = await MountRestoreFixtureAsync();
        try
        {
            IReadOnlyList<string> mounts = [MountedFolder];
            fixture.Guard.Setup(g => g.GetMountPathsAsync(fixture.Share.Id, It.IsAny<CancellationToken>())).ReturnsAsync(mounts);

            var (run, result) = await ExecuteAsync(fixture);

            Assert.Equal(BackupRunStatus.SucceededWithWarnings, run.Status);
            Assert.False(Path.Exists(Path.Combine(fixture.ShareRoot, "Team", "Cloud")));
            Assert.Equal("backup", await File.ReadAllTextAsync(Path.Combine(fixture.ShareRoot, "Team", "new.txt")));
            Assert.Equal([MountedFolder], result!.SkippedItems);
            // What was put back, not the folder it went into, under the user who started the run.
            Assert.Equal(["BackupRestored projects/Team/new.txt"], _audit.Lines);
            Assert.Equal((_user.Id, fixture.RunId), (_audit.Entries[0].ActorUserId!.Value, _audit.Entries[0].CorrelationId!.Value));
            // The mount point gets no metadata row, so its host ACL stays as it is.
            await using var db = NewContext();
            Assert.Equal(["Team/new.txt"], await db.FileMetadata.AsNoTracking().Select(m => m.Path).ToListAsync());
        }
        finally
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task RestoreRun_ReadsTheMountsWhileHoldingTheShareLock()
    {
        var fixture = await MountRestoreFixtureAsync();
        try
        {
            int? freeLockSlots = null;
            IReadOnlyList<string> mounts = [];
            fixture.Guard.Setup(g => g.GetMountPathsAsync(fixture.Share.Id, It.IsAny<CancellationToken>()))
                .Callback(() => freeLockSlots = fixture.Locks.GetLock(fixture.Share.Name).CurrentCount)
                .ReturnsAsync(mounts);

            await ExecuteAsync(fixture);

            // A mount created while the run waited for the lock must still count.
            Assert.Equal(0, freeLockSlots);
        }
        finally
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task RestoreRun_WhenTheMountsCannotBeRead_FailsWithoutMovingAnything_AndReleasesTheLock()
    {
        var fixture = await MountRestoreFixtureAsync();
        try
        {
            fixture.Guard.Setup(g => g.GetMountPathsAsync(fixture.Share.Id, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("database unavailable"));

            var (run, _) = await ExecuteAsync(fixture);

            Assert.Equal(BackupRunStatus.Failed, run.Status);
            Assert.Equal("unexpected_error", run.ErrorCode);
            Assert.False(Path.Exists(Path.Combine(fixture.ShareRoot, "Team", "new.txt")));
            Assert.Equal(1, fixture.Locks.GetLock(fixture.Share.Name).CurrentCount);
        }
        finally
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // Both files are in the way, so each needs its content preserved first; the second attempt fails.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RestoreRun_ThatStopsHalfWay_IsRecorded_WhenItChangedSomething(int failingCapture)
    {
        var captures = 0;
        var versions = new Mock<IFileVersionService>();
        versions.Setup(v => v.CaptureVersionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string?>()))
            .ReturnsAsync(() => ++captures < failingCapture
                ? new VersionCaptureResult(VersionCaptureOutcome.NoPool)
                : throw new IOException("in use"));
        var fixture = await MountRestoreFixtureAsync(versions.Object);
        try
        {
            IReadOnlyList<string> mounts = [];
            fixture.Guard.Setup(g => g.GetMountPathsAsync(fixture.Share.Id, It.IsAny<CancellationToken>())).ReturnsAsync(mounts);
            Directory.CreateDirectory(Path.Combine(fixture.ShareRoot, "Team", "Cloud"));
            string[] files = [Path.Combine(fixture.ShareRoot, "Team", "new.txt"), Path.Combine(fixture.ShareRoot, "Team", "Cloud", "remote.txt")];
            foreach (var file in files)
                await File.WriteAllTextAsync(file, "live");

            var (run, _) = await ExecuteAsync(fixture);

            Assert.Equal(BackupRunStatus.Failed, run.Status);
            Assert.Equal(failingCapture - 1, files.Count(f => File.ReadAllText(f) == "backup"));
            var restored = files.Where(f => File.ReadAllText(f) == "backup")
                .Select(f => $"BackupRestored projects/{Path.GetRelativePath(fixture.ShareRoot, f).Replace('\\', '/')}").ToArray();
            Assert.Equal(restored.Length == 0 ? [] : [.. restored, "BackupRestoredPartly projects/"], _audit.Lines);
        }
        finally
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task RestoreRun_ThatFindsEverythingUnchanged_IsNotRecorded()
    {
        var fixture = await MountRestoreFixtureAsync();
        try
        {
            IReadOnlyList<string> mounts = [];
            fixture.Guard.Setup(g => g.GetMountPathsAsync(fixture.Share.Id, It.IsAny<CancellationToken>())).ReturnsAsync(mounts);
            Directory.CreateDirectory(Path.Combine(fixture.ShareRoot, "Team", "Cloud"));
            await File.WriteAllTextAsync(Path.Combine(fixture.ShareRoot, "Team", "new.txt"), "backup");
            await File.WriteAllTextAsync(Path.Combine(fixture.ShareRoot, "Team", "Cloud", "remote.txt"), "backup");

            var (run, _) = await ExecuteAsync(fixture);

            Assert.Equal(BackupRunStatus.Succeeded, run.Status);
            Assert.Empty(_audit.Lines);
        }
        finally
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // One entry per item would fill the queue of the audit log and push out the entries of others.
    [Fact]
    public async Task RestoreRun_OfVeryManyItems_IsRecordedAsItsFolder()
    {
        var fixture = await MountRestoreFixtureAsync(manyFiles: BackupRestoreExecutor.MaxAuditedItems);
        try
        {
            IReadOnlyList<string> mounts = [];
            fixture.Guard.Setup(g => g.GetMountPathsAsync(fixture.Share.Id, It.IsAny<CancellationToken>())).ReturnsAsync(mounts);

            await ExecuteAsync(fixture);

            Assert.Equal(["BackupRestored projects/"], _audit.Lines);
        }
        finally
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
