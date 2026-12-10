using System.Security.Claims;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Acl;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Core.Storage;
using Kaimo_File_Server.Infrastructure.Storage;
using Kaimo_File_Server.Web.Controllers.WebDav;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Controllers.WebDav;

/// <summary>
/// A write refused by the free-space reserve is 507 Insufficient Storage (RFC 4918), like on
/// the REST API, so clients report "disk full" instead of a generic conflict.
/// </summary>
public sealed class WebDavDiskFullTests : IDisposable
{
    private const long GiB = 1024L * 1024 * 1024;
    private readonly string _root = Directory.CreateTempSubdirectory("kaimo-dav-full-").FullName;
    private readonly WebDavController _sut;

    public WebDavDiskFullTests()
    {
        var share = new ShareDefinition("a", _root, isEnabled: true);
        var user = new UserContext(new User(Guid.NewGuid(), "Test", "test", "hash", "nt"), [], [], []);

        var acl = new Mock<IAclService>();
        acl.Setup(a => a.HasAccessAsync(It.IsAny<UserContext>(), It.IsAny<Guid>(), It.IsAny<string>(),
                It.IsAny<bool>(), It.IsAny<FilePermission>()))
            .ReturnsAsync(true);
        acl.Setup(a => a.HasAccessBatchAsync(It.IsAny<UserContext>(), It.IsAny<Guid>(),
                It.IsAny<IReadOnlyList<(string, bool)>>(), It.IsAny<FilePermission>()))
            .ReturnsAsync((UserContext _, Guid _, IReadOnlyList<(string Path, bool _)> items, FilePermission _)
                => items.ToDictionary(i => i.Path, _ => true));
        var users = new Mock<IUserContextFactory>();
        users.Setup(f => f.CreateByUserIdAsync(user.User.Id)).ReturnsAsync(user);
        var shares = new Mock<IShareRepository>();
        shares.Setup(r => r.GetByNameAsync("a")).ReturnsAsync(share);

        var full = new ServiceCollection()
            .AddSingleton(new DiskSpaceGuard(_ => (1 * GiB, 1000 * GiB)))
            .BuildServiceProvider();
        var factory = new Mock<IFileServiceFactory>();
        factory.Setup(f => f.CreateForShare(It.IsAny<ShareDefinition>()))
            .Returns<ShareDefinition>(s => new FileService(
                new FileSystemStorage(s.Path, s.Id, full), acl.Object, null, s.Id));

        _sut = new WebDavController(users.Object, shares.Object, factory.Object,
            new WebDavLockManager(TimeProvider.System), null!, Kaimo_File_Server.Web.Tests.Services.TestMountRouters.None(factory.Object))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = new ServiceCollection()
                        .AddSingleton(TestGates.AllGloballyOn()).BuildServiceProvider(),
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, user.User.Id.ToString())], "test"))
                }
            }
        };
        _sut.HttpContext.Request.Host = new HostString("localhost");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task Put_when_the_reserve_is_reached_is_507()
    {
        _sut.HttpContext.Request.Path = "/dav/a/new.txt";
        _sut.HttpContext.Request.Body = new MemoryStream([1, 2, 3]);

        var result = await _sut.Put(CancellationToken.None);

        Assert.Equal(StatusCodes.Status507InsufficientStorage, Assert.IsAssignableFrom<StatusCodeResult>(result).StatusCode);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public async Task Delete_still_works_when_the_reserve_is_reached()
    {
        File.WriteAllText(Path.Combine(_root, "old.txt"), "x");
        _sut.HttpContext.Request.Path = "/dav/a/old.txt";

        var result = await _sut.Delete();

        Assert.Equal(StatusCodes.Status204NoContent, Assert.IsAssignableFrom<StatusCodeResult>(result).StatusCode);
    }
}
