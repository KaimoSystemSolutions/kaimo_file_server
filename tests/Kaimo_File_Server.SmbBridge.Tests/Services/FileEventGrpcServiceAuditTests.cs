using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Samba;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Authentication;
using Kaimo_File_Server.Core.Services.Auditing;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.SmbBridge.Grpc;
using Kaimo_File_Server.SmbBridge.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.SmbBridge.Tests.Services;

/// <summary>Every SMB event runs as its user on the SMB channel, which is what the audit log records.</summary>
public sealed class FileEventGrpcServiceAuditTests
{
    private readonly User _alice = new(Guid.NewGuid(), "Alice", "alice", "hash", "nt");
    private readonly Mock<IFileService> _files = new();
    private readonly List<AuditActor?> _actors = [];

    private FileEventGrpcService Service(User? known)
    {
        void Seen() => _actors.Add(AuditActor.Current);
        _files.Setup(f => f.ToAbsolutePath(It.IsAny<string>())).Returns(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        _files.Setup(f => f.NotifyExternalCloseAsync("a.txt", It.IsAny<UserContext>(), It.IsAny<Func<Task<Stream>>>())).Callback(Seen).Returns(Task.CompletedTask);
        _files.Setup(f => f.NotifyExternalMkdirAsync("dir", It.IsAny<UserContext>())).Callback(Seen).Returns(Task.CompletedTask);
        _files.Setup(f => f.NotifyExternalDeleteAsync("a.txt", false)).Callback(Seen).Returns(Task.CompletedTask);
        _files.Setup(f => f.NotifyExternalRenameAsync("a.txt", "b.txt", false, It.IsAny<Guid>())).Callback(Seen).Returns(Task.CompletedTask);

        var share = new ShareDefinition("docs", Path.GetTempPath());
        var shares = new Mock<IShareRepository>();
        shares.Setup(s => s.GetByNameAsync("docs")).ReturnsAsync(share);
        var auth = new Mock<IAuthenticationLookup>();
        auth.Setup(a => a.ResolveUserContextAsync("alice")).ReturnsAsync(new UserContext(_alice, [], [], []));
        var factory = new Mock<IFileServiceFactory>();
        factory.Setup(f => f.CreateForShare(It.IsAny<ShareDefinition>())).Returns(_files.Object);
        var events = new Mock<ISambaLifecycleEventRepository>();
        events.Setup(e => e.TryClaimAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SambaEventClaim(SambaEventClaimResult.Acquired, 1));
        var users = new Mock<IUserRepository>();
        users.Setup(u => u.GetByUsernameAsync("alice")).ReturnsAsync(known);
        return new FileEventGrpcService(factory.Object, shares.Object, auth.Object, events.Object,
            NullLogger<FileEventGrpcService>.Instance, users: users.Object);
    }

    private static NotifyPathRequest Request(string path, bool isDirectory = false) => new()
    {
        EventId = Guid.NewGuid().ToString("N"), Username = "alice", Share = "docs", Path = path, IsDirectory = isDirectory,
    };

    [Fact]
    public async Task EveryEvent_RunsAsItsUserOverSmb()
    {
        var service = Service(_alice);

        await service.NotifyClose(new NotifyCloseRequest
        {
            EventId = Guid.NewGuid().ToString("N"), Username = "alice", Share = "docs", Path = "a.txt", CaptureId = Guid.NewGuid().ToString("N"),
        }, null!);
        await service.NotifyMkdir(Request("dir", isDirectory: true), null!);
        await service.NotifyDelete(Request("a.txt"), null!);
        await service.NotifyRename(new NotifyRenameRequest
        {
            EventId = Guid.NewGuid().ToString("N"), Username = "alice", Share = "docs", OldPath = "a.txt", NewPath = "b.txt",
        }, null!);

        Assert.Equal(Enumerable.Repeat(new AuditActor(_alice.Id, "alice", SecurityChannel.Smb), 4), _actors);
        Assert.Null(AuditActor.Current);
    }

    // An event may be processed after its account was deleted; the name still tells who it was.
    [Fact]
    public async Task UnknownUser_IsRecordedByName()
    {
        Assert.True((await Service(known: null).NotifyDelete(Request("a.txt"), null!)).Ok);

        Assert.Equal([new AuditActor(null, "alice", SecurityChannel.Smb)], _actors);
    }
}
