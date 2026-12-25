using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Departments;

public partial class DepartmentViewModelDatabaseTests
{
    // ─────────────────────── Selecting something else while an action runs ───────────────────────

    /// <summary>The action was confirmed and authorized for one department and must not reach another.</summary>
    [Theory]
    [InlineData("save", "select")]
    [InlineData("save", "cancel")]
    [InlineData("save", "create")]
    [InlineData("delete", "select")]
    [InlineData("delete", "create")]
    public async Task Action_WhileSomethingElseIsClicked_ChangesOnlyItsOwnDepartment(string action, string click)
    {
        var sut = BuildGlobalAdminSut(SeedUser("admin"));
        var first = SeedDepartment("First");
        var second = SeedDepartment("Second");
        await sut.LoadAsync();
        await sut.SelectAsync(sut.Departments.Single(d => d.Id == first.Id));
        await sut.StartEditAsync();
        sut.EditName = "Renamed";
        var permission = new TaskCompletionSource<bool>();
        _mgmtAuth.Setup(m => m.CanManageDepartmentAsync(It.IsAny<UserContext>(), It.IsAny<Guid>(), It.IsAny<ManagementPermission>()))
            .Returns(permission.Task);
        _mgmtAuth.Setup(m => m.HasGlobalPermissionAsync(It.IsAny<UserContext>(), It.IsAny<ManagementPermission>()))
            .Returns(permission.Task);

        var running = action == "save" ? sut.SaveAsync() : sut.ConfirmDeleteAsync();
        Assert.False(running.IsCompleted);
        var clicked = Task.CompletedTask;
        switch (click)
        {
            case "select": clicked = sut.SelectAsync(sut.Departments.Single(d => d.Id == second.Id)); break;
            case "cancel": sut.CancelEdit(); break;
            default: sut.StartCreate(); break;
        }
        var busy = sut.IsSaving;
        permission.SetResult(true);
        await Task.WhenAll(running, clicked);

        Assert.True(busy);
        Assert.Null(sut.ErrorMessage);
        await using var db = NewContext();
        Assert.Equal(action == "save" ? "Renamed" : null, (await db.Departments.FindAsync(first.Id))?.Name);
        Assert.Equal("Second", (await db.Departments.FindAsync(second.Id))?.Name);
    }
}
