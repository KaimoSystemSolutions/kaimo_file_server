using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Department;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Acl;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Infrastructure.Tests.ExternalStorage.CloudSync;

/// <summary>
/// A push runs in the user's context through the real <see cref="FileService"/>,
/// <see cref="AclService"/> and <see cref="FileSystemStorage"/>: Deny entries, the department
/// default and the home-folder rules decide what reaches the remote, on a full run and on the
/// indexed run that follows it.
/// </summary>
public class CloudSyncPushAclRegressionTests : IDisposable
{
    private const FilePermission ReadWrite = FilePermission.ReadAll | FilePermission.WriteAll;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kaimo-push-acl-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, List<AccessEntry>> _acl = new(StringComparer.OrdinalIgnoreCase);
    private readonly Department _dept = new("Team") { DefaultFilePermission = (long)ReadWrite };
    private readonly Mock<IManagementAuthService> _mgmt = new();
    private readonly User _user = new(Guid.NewGuid(), "Anna", "anna", "hash", "nthash");

    public CloudSyncPushAclRegressionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Push_ExplicitDenyBelowAnAllowingDepartmentDefault_KeepsTheFolderOffTheRemote()
    {
        var share = new ShareDefinition("team", _root, _dept.Id);
        WriteFile("data/open/a.txt");
        WriteFile("data/secret/b.txt");
        Deny("data/secret", FilePermission.ListReadData);

        var remote = await PushTwiceAsync(share, Member(), "data");

        Assert.Contains("/r/open/a.txt", remote.Uploads);
        Assert.DoesNotContain(remote.Uploads, path => path.Contains("secret"));
        Assert.DoesNotContain(remote.Folders, path => path.Contains("secret"));
    }

    [Fact]
    public async Task Push_DepartmentDefault_GrantsMembersOnly()
    {
        var share = new ShareDefinition("team", _root, _dept.Id);
        WriteFile("data/a.txt");

        var remote = await PushTwiceAsync(share, Member(), "data");
        Assert.Contains("/r/a.txt", remote.Uploads);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => PushTwiceAsync(share, Outsider(), "data"));
    }

    [Fact]
    public async Task Push_HomeShare_IgnoresTheDepartmentDefaultForAForeignHome()
    {
        var share = new ShareDefinition("users", _root, _dept.Id) { IsUserHomes = true };
        var owner = Guid.NewGuid().ToString("D");
        WriteFile($"{owner}/doc.txt");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => PushTwiceAsync(share, Member(), owner));
    }

    [Fact]
    public async Task Push_HomeShare_OwnHomeAndAccessHomeContentsAreSynced()
    {
        var share = new ShareDefinition("users", _root, _dept.Id) { IsUserHomes = true };
        var own = _user.Id.ToString("D");
        WriteFile($"{own}/mine.txt");
        Allow(own, _user.Id, ReadWrite);
        var other = Guid.NewGuid();
        WriteFile($"{other:D}/theirs.txt");
        _mgmt.Setup(m => m.CanManageUserAsync(It.IsAny<UserContext>(), other, ManagementPermission.AccessHomeContents))
            .ReturnsAsync(true);

        var ownRemote = await PushTwiceAsync(share, Member(), own);
        var otherRemote = await PushTwiceAsync(share, Member(), other.ToString("D"));

        Assert.Contains("/r/mine.txt", ownRemote.Uploads);
        Assert.Contains("/r/theirs.txt", otherRemote.Uploads);
    }

    [Fact]
    public async Task Push_Mirror_KeepsTheRemoteCopyOfAFolderTheSyncUserCanNoLongerSee()
    {
        // Losing read access is not a local deletion: the mirror must not delete what it cannot see.
        var share = new ShareDefinition("team", _root, _dept.Id);
        WriteFile("data/open/a.txt");
        WriteFile("data/secret/b.txt");
        var remote = new RecordingRemote();
        await MirrorAsync(share, remote);
        Assert.Contains("/r/secret/b.txt", remote.Uploads);

        Deny("data/secret", FilePermission.ListReadData);
        await MirrorAsync(share, remote);

        Assert.Empty(remote.Deletes);
    }

    [Fact]
    public async Task Push_Mirror_StillDeletesAFolderDeletedLocally()
    {
        var share = new ShareDefinition("team", _root, _dept.Id);
        WriteFile("data/open/a.txt");
        WriteFile("data/gone/b.txt");
        var remote = new RecordingRemote();
        await MirrorAsync(share, remote);

        Directory.Delete(Path.Combine(_root, "data", "gone"), recursive: true);
        await MirrorAsync(share, remote);

        Assert.Equal(["/r/gone"], remote.Deletes);
    }

    private async Task MirrorAsync(ShareDefinition share, RecordingRemote remote)
    {
        ICloudConnection connection = remote;
        await connection.SyncAsync(CreateFileService(share), Member(), "/r", "data", SyncMode.Push,
            new CloudSyncTransferOptions(new CloudSyncAdvancedSettings { PushMirror = true }));
    }

    // A full run, then the indexed run that skips unchanged folders; both must hold the same rules.
    private async Task<RecordingRemote> PushTwiceAsync(ShareDefinition share, UserContext user, string localPath)
    {
        var files = CreateFileService(share);
        var remote = new RecordingRemote();
        ICloudConnection connection = remote;
        var index = await connection.SyncAsync(files, user, "/r", localPath, SyncMode.Push,
            new CloudSyncTransferOptions(new CloudSyncAdvancedSettings()));
        int uploads = remote.Uploads.Count;

        await connection.SyncAsync(files, user, "/r", localPath, SyncMode.Push,
            new CloudSyncTransferOptions(new CloudSyncAdvancedSettings()), previousManifest: index);

        Assert.Equal(uploads, remote.Uploads.Count); // nothing changed, nothing re-sent
        return remote;
    }

    private FileService CreateFileService(ShareDefinition share)
    {
        var shares = new Mock<IShareRepository>();
        shares.Setup(r => r.GetByIdAsync(share.Id)).ReturnsAsync(share);

        var depts = new Mock<IDepartmentRepository>();
        depts.Setup(r => r.GetByIdAsync(_dept.Id)).ReturnsAsync(_dept);
        depts.Setup(r => r.GetAncestorChainAsync(It.IsAny<Guid>())).ReturnsAsync(new List<Department>());
        depts.Setup(r => r.GetDescendantIdsAsync(It.IsAny<Guid>())).ReturnsAsync(new HashSet<Guid>());

        var acls = new Mock<IAclRepository>();
        acls.Setup(r => r.GetAclsForPathsAsync(share.Id, It.IsAny<List<string>>()))
            .ReturnsAsync((Guid _, List<string> paths) => paths
                .Where(_acl.ContainsKey)
                .Select(path => (path, true, _acl[path]))
                .ToList());

        _mgmt.Setup(m => m.BeginEvaluationScope()).Returns(Mock.Of<IDisposable>());

        var services = new ServiceCollection();
        services.AddSingleton(shares.Object);
        services.AddSingleton(depts.Object);
        services.AddSingleton(acls.Object);
        services.AddSingleton(_mgmt.Object);
        var acl = CreateAcl(services.BuildServiceProvider());

        return new FileService(new FileSystemStorage(_root, share.Id, null), acl, null, share.Id,
            recycleRootDepth: share.RecycleRootDepth);
    }

    /// <summary>The ACL service the file service checks with; the run-session variant overrides it.</summary>
    protected virtual IAclService CreateAcl(IServiceProvider services) => new AclService(services);

    private UserContext Member() => new(_user, [], [], [], [_dept]);

    private UserContext Outsider() => new(_user, [], [], [], []);

    private void Allow(string path, Guid principal, FilePermission permissions)
        => Entries(path).Add(new AccessEntry(principal, AclEntryType.Allow, permissions, AclInheritance.Everything));

    private void Deny(string path, FilePermission permissions)
        => Entries(path).Add(new AccessEntry(_user.Id, AclEntryType.Deny, permissions, AclInheritance.Everything));

    private List<AccessEntry> Entries(string path)
        => _acl.TryGetValue(path, out var entries) ? entries : _acl[path] = [];

    private void WriteFile(string relative)
    {
        var full = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, relative);
    }

    /// <summary>A remote that keeps what was pushed, so the indexed run sees the first run's result.</summary>
    private sealed class RecordingRemote : ICloudConnection
    {
        private readonly Dictionary<string, CloudItemMeta> _items = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Uploads { get; } = [];
        public List<string> Folders { get; } = [];
        public List<string> Deletes { get; } = [];
        public string ServiceName => "recording";

        public Task DeleteAsync(string path, bool isDirectory, CancellationToken cancellationToken = default)
        {
            Deletes.Add(path);
            string prefix = path + "/";
            foreach (var key in _items.Keys
                         .Where(key => key.Equals(path, StringComparison.OrdinalIgnoreCase)
                                       || key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                         .ToList())
                _items.Remove(key);
            return Task.CompletedTask;
        }

        public Task Dispose() => Task.CompletedTask;

        public async Task UploadAsync(string path, Stream data, DateTime modifiedTime, CancellationToken cancellationToken = default)
        {
            using var copy = new MemoryStream();
            await data.CopyToAsync(copy, cancellationToken);
            Uploads.Add(path);
            _items[path] = new CloudItemMeta(false, NameOf(path), path, copy.Length, modifiedTime);
        }

        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
        {
            Folders.Add(path);
            _items[path] = new CloudItemMeta(true, NameOf(path), path, 0, DateTime.MinValue);
            return Task.CompletedTask;
        }

        private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

        public Task<IReadOnlyList<CloudItemMeta>> ListAsync(string path, CancellationToken cancellationToken = default)
        {
            string prefix = path.TrimEnd('/') + "/";
            IReadOnlyList<CloudItemMeta> children = _items.Values
                .Where(item => item.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                               && item.Path.IndexOf('/', prefix.Length) < 0)
                .ToList();
            return Task.FromResult(children);
        }

        public Task DownloadAsync(string path, Stream target, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<long> GetDirectorySizeAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult(0L);
    }
}
