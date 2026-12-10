using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Acl;
using Kaimo_File_Server.Core.Security.Authentication;
using Kaimo_File_Server.Core.Services.DataServices;
using Kaimo_File_Server.Core.Storage;
using Kaimo_File_Server.SmbBridge.Grpc;
using Kaimo_File_Server.SmbBridge.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.SmbBridge.Tests.Services;

/// <summary>
/// SMB writes bypass FileSystemStorage (smbd writes the file itself), so the free-space
/// reserve is enforced when the open is authorized: no new files and no write handles once
/// the reserve is reached; reading and deleting keep working so space can be freed.
/// </summary>
public sealed class AuthzGrpcServiceDiskFullTests : IDisposable
{
    private const long GiB = 1024L * 1024 * 1024;
    private const uint ReadData = 0x1, WriteData = 0x2, AppendData = 0x4, ReadAttributes = 0x80,
        Delete = 0x00010000, MaximumAllowed = 0x02000000;

    private readonly string _root = Directory.CreateTempSubdirectory("kaimo-authz-full-").FullName;
    private long _free = 1 * GiB;
    private readonly AuthzGrpcService _sut;

    public AuthzGrpcServiceDiskFullTests()
    {
        File.WriteAllText(Path.Combine(_root, "report.txt"), "x");
        var share = new ShareDefinition("share", _root, isEnabled: true);
        var user = new UserContext(new User(Guid.NewGuid(), "Alice", "alice", "hash", "nt"), [], [], []);

        var auth = new Mock<IAuthenticationLookup>();
        auth.Setup(a => a.ResolveUserContextAsync("alice")).ReturnsAsync(user);
        var shares = new Mock<IShareRepository>();
        shares.Setup(s => s.GetByNameAsync("share")).ReturnsAsync(share);
        var acl = new Mock<IAclService>();
        acl.Setup(a => a.HasAccessAsync(It.IsAny<UserContext>(), It.IsAny<Guid>(), It.IsAny<string>(),
                It.IsAny<bool>(), It.IsAny<FilePermission>()))
            .ReturnsAsync(true);

        _sut = new AuthzGrpcService(
            new Mock<IUserRepository>().Object, shares.Object, auth.Object, acl.Object,
            new Mock<ISmbConfigStore>().Object, NullLogger<AuthzGrpcService>.Instance,
            diskSpace: new DiskSpaceGuard(_ => (_free, 1000 * GiB)));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private Task<AuthorizeReply> Open(uint mask, string path = "report.txt", bool create = false, bool directory = false)
        => _sut.AuthorizeOpen(new AuthorizeOpenRequest
        {
            Username = "alice", Share = "share", Path = path, AccessMask = mask,
            WantsCreate = create, CreateDirectory = directory,
        }, null!);

    [Fact]
    public async Task WriteHandle_IsDenied_WhenTheReserveIsReached()
    {
        var reply = await Open(WriteData);

        Assert.False(reply.Allow);
        Assert.Contains("storage", reply.Reason);
    }

    [Fact]
    public async Task AppendHandle_IsDenied_WhenTheReserveIsReached()
        => Assert.False((await Open(AppendData)).Allow);

    [Fact]
    public async Task NewFile_IsDenied_WhenTheReserveIsReached()
        => Assert.False((await Open(ReadData, path: "new.txt", create: true)).Allow);

    [Fact]
    public async Task NewFolder_IsAllowed_WhenTheReserveIsReached()
        => Assert.True((await Open(ReadData, path: "folder", create: true, directory: true)).Allow);

    [Fact]
    public async Task Read_and_Delete_AreAllowed_WhenTheReserveIsReached()
    {
        Assert.True((await Open(ReadData)).Allow);
        Assert.True((await Open(Delete)).Allow);
    }

    [Fact]
    public async Task MaximumAllowed_DropsTheWriteBits_WhenTheReserveIsReached()
    {
        // Explorer opens with MAXIMUM_ALLOWED: the file must still open, just not for writing.
        var reply = await Open(MaximumAllowed);

        Assert.True(reply.Allow);
        Assert.Equal(0u, reply.GrantedAccessMask & (WriteData | AppendData));
        Assert.NotEqual(0u, reply.GrantedAccessMask & ReadAttributes);
    }

    [Fact]
    public async Task ExistingFolder_WithAddFileAndAddSubfolderAccess_IsAllowed()
    {
        // On a folder these bits mean "add file" / "add subfolder" (robocopy /DCOPY:T opens
        // folders with GENERIC_WRITE); new files are still refused when they are created.
        Directory.CreateDirectory(Path.Combine(_root, "docs"));

        Assert.True((await Open(WriteData | AppendData, path: "docs")).Allow);
    }

    [Fact]
    public async Task ExistingFolder_MaximumAllowed_KeepsAddSubfolder()
    {
        Directory.CreateDirectory(Path.Combine(_root, "docs"));

        var reply = await Open(MaximumAllowed, path: "docs");

        Assert.True(reply.Allow);
        Assert.NotEqual(0u, reply.GrantedAccessMask & AppendData);
    }

    [Fact]
    public async Task WriteHandle_IsAllowed_WithEnoughSpace()
    {
        _free = 500 * GiB;
        Assert.True((await Open(WriteData)).Allow);
    }
}
