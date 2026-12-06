using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Department;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Acl;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Core.Tests.Security;

/// <summary>
/// <see cref="AclRunSession"/> resolves the share and the department default once per run,
/// while the ACL rows are still read on every check.
/// </summary>
public class AclRunSessionTests
{
    private readonly Dictionary<string, List<AccessEntry>> _acl = new(StringComparer.OrdinalIgnoreCase);
    private readonly Department _dept = new("Team") { DefaultFilePermission = (long)FilePermission.ReadAll };
    private readonly User _user = new(Guid.NewGuid(), "Anna", "anna", "hash", "nthash");
    private readonly Mock<IShareRepository> _shares = new();
    private readonly Mock<IDepartmentRepository> _depts = new();
    private readonly Mock<IAclRepository> _acls = new();
    private readonly Mock<IManagementAuthService> _mgmt = new();
    private readonly ShareDefinition _share;

    public AclRunSessionTests()
    {
        _share = new ShareDefinition("team", "/data/team", _dept.Id);
        _shares.Setup(r => r.GetByIdAsync(_share.Id)).ReturnsAsync(() => _share);
        _depts.Setup(r => r.GetByIdAsync(_dept.Id)).ReturnsAsync(_dept);
        _depts.Setup(r => r.GetAncestorChainAsync(It.IsAny<Guid>())).ReturnsAsync(new List<Department>());
        _depts.Setup(r => r.GetDescendantIdsAsync(It.IsAny<Guid>())).ReturnsAsync(new HashSet<Guid>());
        _acls.Setup(r => r.GetAclsForPathsAsync(_share.Id, It.IsAny<List<string>>()))
            .ReturnsAsync((Guid _, List<string> paths) => paths
                .Where(_acl.ContainsKey)
                .Select(path => (path, true, _acl[path]))
                .ToList());
        _mgmt.Setup(m => m.BeginEvaluationScope()).Returns(Mock.Of<IDisposable>());
    }

    private AclRunSession CreateSession()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => _shares.Object);
        services.AddScoped(_ => _depts.Object);
        services.AddScoped(_ => _acls.Object);
        services.AddScoped(_ => _mgmt.Object);
        return new AclRunSession(services.BuildServiceProvider());
    }

    private UserContext Member() => new(_user, [], [], [], [_dept]);

    [Fact]
    public async Task ManyChecks_ResolveShareAndDepartmentOnce_ButReadAclRowsEveryTime()
    {
        var sut = CreateSession();
        var user = Member();

        for (var i = 0; i < 5; i++)
        {
            Assert.True(await sut.HasAccessAsync(user, _share.Id, $"f{i}", true, FilePermission.ListReadData));
            var batch = await sut.HasAccessBatchAsync(user, _share.Id,
                [($"f{i}/a.txt", false), ($"f{i}/b", true)], FilePermission.ListReadData);
            Assert.All(batch.Values, Assert.True);
        }

        _shares.Verify(r => r.GetByIdAsync(_share.Id), Times.Once);
        _depts.Verify(r => r.GetByIdAsync(_dept.Id), Times.Once);
        _acls.Verify(r => r.GetAclsForPathsAsync(_share.Id, It.IsAny<List<string>>()), Times.Exactly(10));
    }

    [Fact]
    public async Task DenyAddedDuringTheRun_TakesEffectOnTheNextCheck()
    {
        var sut = CreateSession();
        var user = Member();
        Assert.True(await sut.HasAccessAsync(user, _share.Id, "secret", true, FilePermission.ListReadData));

        _acl["secret"] = [new AccessEntry(_user.Id, AclEntryType.Deny, FilePermission.ListReadData, AclInheritance.Everything)];

        Assert.False(await sut.HasAccessAsync(user, _share.Id, "secret", true, FilePermission.ListReadData));
        var batch = await sut.HasAccessBatchAsync(user, _share.Id, [("secret/x.txt", false)], FilePermission.ListReadData);
        Assert.False(batch["secret/x.txt"]);
    }

    [Fact]
    public async Task OutsiderInTheSameSession_GetsItsOwnDepartmentDecision()
    {
        var sut = CreateSession();
        Assert.True(await sut.HasAccessAsync(Member(), _share.Id, "a", true, FilePermission.ListReadData));

        var outsider = new UserContext(new User(Guid.NewGuid(), "Ben", "ben", "hash", "nthash"), [], [], [], []);
        Assert.False(await sut.HasAccessAsync(outsider, _share.Id, "a", true, FilePermission.ListReadData));
    }

    [Fact]
    public async Task HomeShare_AccessHomeContentsDecision_IsCachedPerOwnerForTheRun()
    {
        _share.IsUserHomes = true;
        var owner = Guid.NewGuid();
        _mgmt.Setup(m => m.CanManageUserAsync(It.IsAny<UserContext>(), owner, ManagementPermission.AccessHomeContents))
            .ReturnsAsync(true);
        var sut = CreateSession();
        var user = Member();

        for (var i = 0; i < 3; i++)
            Assert.True(await sut.HasAccessAsync(user, _share.Id, $"{owner:D}/f{i}", true, FilePermission.ListReadData));

        _mgmt.Verify(m => m.CanManageUserAsync(It.IsAny<UserContext>(), owner, ManagementPermission.AccessHomeContents),
            Times.Once);
    }

    [Fact]
    public async Task HomeShare_RootListingDecision_IsCachedForTheRun()
    {
        _share.IsUserHomes = true;
        _mgmt.Setup(m => m.HasAnyPermissionAsync(It.IsAny<UserContext>(), ManagementPermission.AccessHomeContents))
            .ReturnsAsync(true);
        var sut = CreateSession();
        var user = Member();

        for (var i = 0; i < 3; i++)
            Assert.True(await sut.HasAccessAsync(user, _share.Id, "", true, FilePermission.ListReadData));

        _mgmt.Verify(m => m.HasAnyPermissionAsync(It.IsAny<UserContext>(), ManagementPermission.AccessHomeContents),
            Times.Once);
    }

    [Fact]
    public async Task HomeShare_EmptyGuidFolder_NeverReusesTheRootDecision()
    {
        _share.IsUserHomes = true;
        _mgmt.Setup(m => m.HasAnyPermissionAsync(It.IsAny<UserContext>(), ManagementPermission.AccessHomeContents))
            .ReturnsAsync(true);
        _mgmt.Setup(m => m.CanManageUserAsync(It.IsAny<UserContext>(), It.IsAny<Guid>(), ManagementPermission.AccessHomeContents))
            .ReturnsAsync(true);
        var sut = CreateSession();
        var user = Member();

        Assert.True(await sut.HasAccessAsync(user, _share.Id, "", true, FilePermission.ListReadData));
        Assert.False(await sut.HasAccessAsync(user, _share.Id, $"{Guid.Empty:D}/f", true, FilePermission.ListReadData));

        _mgmt.Verify(m => m.CanManageUserAsync(It.IsAny<UserContext>(), Guid.Empty, It.IsAny<ManagementPermission>()),
            Times.Never);
    }

    [Fact]
    public async Task SeparateSessions_DoNotShareTheCache()
    {
        await CreateSession().HasAccessAsync(Member(), _share.Id, "a", true, FilePermission.ListReadData);
        await CreateSession().HasAccessAsync(Member(), _share.Id, "a", true, FilePermission.ListReadData);

        _shares.Verify(r => r.GetByIdAsync(_share.Id), Times.Exactly(2));
    }
}
