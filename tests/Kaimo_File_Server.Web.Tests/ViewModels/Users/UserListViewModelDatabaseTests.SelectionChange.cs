using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Web.Components.ViewModels;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Users;

public partial class UserListViewModelDatabaseTests
{
    // ═══════════════════ Selecting something else while an action runs ═══════════════════

    /// <summary>
    /// The actions read the selection and the form again after every await. Both must therefore stay
    /// as they are until the action has ended, or it hits an entry nobody confirmed or authorized.
    /// </summary>
    [Fact]
    public async Task DeleteUser_WhileAnotherIsClicked_DeletesTheConfirmedOne()
    {
        var admin = SeedUser("admin");
        var anna = SeedUser("anna");
        var bert = SeedUser("bert");
        var sut = BuildGlobalAdminSut(admin);
        await sut.LoadAsync();
        await sut.SelectUserAsync(sut.Users.Single(u => u.Id == anna.Id));
        var permission = PendingUserPermission(anna.Id, ManagementPermission.DeleteUsers);

        var delete = sut.ConfirmDeleteUserAsync();
        await sut.SelectUserAsync(sut.Users.Single(u => u.Id == bert.Id));
        Assert.True(sut.IsSaving);
        permission.SetResult(true);
        await delete;

        await using var db = NewContext();
        Assert.Equal(["admin", "bert"], await db.Users.Select(u => u.Username).OrderBy(n => n).ToListAsync());
        Assert.False(sut.IsSaving);
    }

    [Fact]
    public async Task DeleteGroup_WhileAnotherIsClicked_DeletesTheConfirmedOne()
    {
        var sut = BuildGlobalAdminSut(SeedUser("admin"));
        var first = SeedGroup("First");
        var second = SeedGroup("Second");
        await sut.LoadAsync();
        await sut.SwitchTabAsync(AdminTab.Groups);
        await sut.SelectGroupAsync(sut.Groups.Single(g => g.Id == first.Id));
        var permission = new TaskCompletionSource<bool>();
        _mgmtAuth.Setup(m => m.CanManageGroupAsync(It.IsAny<UserContext>(), first.Id, ManagementPermission.DeleteGroups))
            .Returns(permission.Task);

        var delete = sut.ConfirmDeleteGroupAsync();
        await sut.SelectGroupAsync(sut.Groups.Single(g => g.Id == second.Id));
        permission.SetResult(true);
        await delete;

        await using var db = NewContext();
        Assert.False(await db.Groups.AnyAsync(g => g.Id == first.Id));
        Assert.True(await db.Groups.AnyAsync(g => g.Id == second.Id));
    }

    [Theory]
    [InlineData("select")]
    [InlineData("tab")]
    [InlineData("cancel")]
    [InlineData("create")]
    public async Task SaveUser_WhileSomethingElseIsClicked_SavesTheWholeForm(string click)
    {
        var admin = SeedUser("admin");
        var anna = SeedUser("anna");
        var bert = SeedUser("bert");
        var sut = BuildGlobalAdminSut(admin);
        await sut.LoadAsync();
        await sut.SelectUserAsync(sut.Users.Single(u => u.Id == anna.Id));
        await sut.StartEditUserAsync();
        sut.EditUserName = "Anna New";
        sut.NewPassword = sut.ConfirmPassword = "Passw0rd!Long";
        var permission = PendingUserPermission(anna.Id, ManagementPermission.EditUserProfiles);

        var save = sut.SaveUserAsync();
        switch (click)
        {
            case "select": await sut.SelectUserAsync(sut.Users.Single(u => u.Id == bert.Id)); break;
            case "tab": await sut.SwitchTabAsync(AdminTab.Groups); break;
            case "cancel": sut.CancelEdit(); break;
            default: sut.StartCreateUser(); break;
        }
        permission.SetResult(true);
        await save;

        Assert.Null(sut.ErrorMessage);
        await using var db = NewContext();
        var saved = await db.Users.SingleAsync(u => u.Id == anna.Id);
        Assert.Equal("Anna New", saved.Name);
        Assert.True(_passwords.VerifyPassword("Passw0rd!Long", saved.PasswordHash));
        Assert.Equal(bert.Name, (await db.Users.SingleAsync(u => u.Id == bert.Id)).Name);
        Assert.Equal(anna.Id, sut.SelectedUser?.Id);
    }

    [Fact]
    public async Task CreateUser_WhileCancelIsClicked_CreatesTheUserAsEntered()
    {
        var sut = BuildGlobalAdminSut(SeedUser("admin"));
        var department = SeedDepartment("Sales");
        await sut.LoadAsync();
        sut.StartCreateUser();
        sut.CreateUserName = "Charlie";
        sut.CreateUserUsername = "charlie";
        sut.CreateUserPassword = "Passw0rd!Long";
        sut.CreateUserDepartmentId = department.Id;
        var permission = new TaskCompletionSource<bool>();
        _mgmtAuth.Setup(m => m.CanCreateUserInDepartmentAsync(It.IsAny<UserContext>(), department.Id)).Returns(permission.Task);

        var create = sut.CreateUserAsync();
        sut.CancelCreate();
        permission.SetResult(true);
        await create;

        await using var db = NewContext();
        var created = await db.Users.SingleAsync(u => u.Username != "admin");
        Assert.Equal("charlie", created.Username);
        Assert.True(_passwords.VerifyPassword("Passw0rd!Long", created.PasswordHash));
    }

    private TaskCompletionSource<bool> PendingUserPermission(Guid userId, ManagementPermission required)
    {
        var permission = new TaskCompletionSource<bool>();
        _mgmtAuth.Setup(m => m.CanManageUserAsync(It.IsAny<UserContext>(), userId, required)).Returns(permission.Task);
        return permission;
    }
}
