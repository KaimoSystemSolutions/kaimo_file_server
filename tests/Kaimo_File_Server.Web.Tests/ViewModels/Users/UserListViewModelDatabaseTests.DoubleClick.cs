using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Users;

public partial class UserListViewModelDatabaseTests
{
    // ═══════════════════ Double click ═══════════════════

    /// <summary>Group and role names are not unique, so a second click would create a second one.</summary>
    [Theory]
    [InlineData("group")]
    [InlineData("role")]
    public async Task Create_ClickedTwiceDuringThePermissionCheck_CreatesOne(string kind)
    {
        var sut = BuildGlobalAdminSut(SeedUser("admin"));
        await sut.LoadAsync();
        sut.CreateGroupName = sut.CreateRoleName = "Night shift";
        sut.CreateGroupDepartmentId = SeedDepartment("Sales").Id;
        var permission = PendingPermission();
        Func<Task> create = kind == "group" ? sut.CreateGroupAsync : sut.CreateRoleAsync;

        var first = create();
        Assert.True(sut.IsSaving);
        var second = create();
        permission.SetResult(true);
        await Task.WhenAll(first, second);

        await using var db = NewContext();
        Assert.Equal(1, kind == "group"
            ? await db.Groups.CountAsync(g => g.Name == "Night shift")
            : await db.Roles.CountAsync(r => r.Name == "Night shift"));
        Assert.False(sut.IsSaving);
        Assert.Null(sut.ErrorMessage);
    }

    [Fact]
    public async Task Create_WhenDenied_UnlocksTheFormAgain()
    {
        var sut = BuildGlobalAdminSut(SeedUser("admin"));
        await sut.LoadAsync();
        sut.CreateRoleName = "Night shift";
        var permission = PendingPermission();

        var create = sut.CreateRoleAsync();
        Assert.True(sut.IsSaving);
        permission.SetResult(false);
        await create;

        Assert.False(sut.IsSaving);
        Assert.NotNull(sut.ErrorMessage);
    }

    /// <summary>Saving one's own profile runs through the shared save, which must not block itself.</summary>
    [Fact]
    public async Task SaveUser_OwnProfileWithoutAdminRights_StillSaves()
    {
        var user = SeedUser("anna");
        var sut = BuildGlobalAdminSut(user);
        await sut.LoadAsync();
        await sut.SelectUserAsync(sut.Users.Single(u => u.Id == user.Id));
        await sut.StartEditUserAsync();
        _mgmtAuth.Setup(m => m.CanManageUserAsync(It.IsAny<UserContext>(), user.Id, ManagementPermission.EditUserProfiles))
            .ReturnsAsync(false);
        sut.EditUserFirstName = "Anna";

        await sut.SaveUserAsync();

        Assert.Null(sut.ErrorMessage);
        Assert.False(sut.IsSaving);
        await using var db = NewContext();
        Assert.Equal("Anna", (await db.Users.FindAsync(user.Id))!.FirstName);
    }

    private TaskCompletionSource<bool> PendingPermission()
    {
        var permission = new TaskCompletionSource<bool>();
        _mgmtAuth.Setup(m => m.CanManageDepartmentAsync(It.IsAny<UserContext>(), It.IsAny<Guid>(), ManagementPermission.CreateGroups))
            .Returns(permission.Task);
        _mgmtAuth.Setup(m => m.HasGlobalPermissionAsync(It.IsAny<UserContext>(), ManagementPermission.AssignRoles))
            .Returns(permission.Task);
        return permission;
    }
}
