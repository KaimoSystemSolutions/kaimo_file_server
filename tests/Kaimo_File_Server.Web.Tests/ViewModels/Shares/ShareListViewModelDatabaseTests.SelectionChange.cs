using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services.Ui;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Shares;

public partial class ShareListViewModelDatabaseTests
{
    // ─────────────────────── Selecting another share while an action runs ───────────────────────

    /// <summary>
    /// A rename waits for the share lock and a pool move copies data, so the list stays usable
    /// meanwhile. The action must still change the share it was started (and authorized) for.
    /// </summary>
    [Theory]
    [InlineData("enabled")]
    [InlineData("hidden")]
    [InlineData("recycle")]
    [InlineData("limits")]
    [InlineData("rename")]
    [InlineData("pool")]
    [InlineData("delete")]
    public async Task Action_WhileAnotherShareIsSelected_ChangesOnlyItsOwnShare(string action)
    {
        var actor = SeedUser("admin");
        var seeded = SeedPoolShare("first");
        var otherSeed = SeedPoolShare("second");
        Directory.CreateDirectory(seeded.Path);
        Directory.CreateDirectory(otherSeed.Path);
        var (sut, _) = await LoadAndSelectAsync(seeded, actor);
        var before = await StateAsync(seeded.Id);
        var otherBefore = await StateAsync(otherSeed.Id);
        var permission = new TaskCompletionSource<bool>();
        _mgmtAuth.Setup(m => m.CanManageShareAsync(It.IsAny<UserContext>(), seeded.Id, It.IsAny<ManagementPermission>()))
            .Returns(permission.Task);
        sut.EditSharePoolPath = _storagePools[action == "pool" ? 1 : 0];
        if (action == "rename") sut.EditShareName = "renamed";

        var running = action switch
        {
            "enabled" => sut.ToggleShareEnabledAsync(),
            "hidden" => sut.ToggleShareHiddenAsync(),
            "recycle" => sut.ToggleRecycleEnabledAsync(),
            "limits" => sut.SaveRecycleLimitsAsync(new RecycleLimits(RecycleLimitMode.Inherit, null, 7)),
            "rename" => sut.RenameShareAsync(),
            "pool" => sut.ChangeStoragePoolAsync(),
            _ => sut.DeleteShareAsync(),
        };
        sut.SelectShare(sut.Shares.Single(s => s.Id == otherSeed.Id));
        permission.SetResult(true);

        Assert.True(await running, sut.EditErrorMessage);
        Assert.NotEqual(before, await StateAsync(seeded.Id));
        Assert.Equal(otherBefore, await StateAsync(otherSeed.Id));
        // The panel keeps showing the share selected meanwhile, with its own form values.
        Assert.Equal(otherSeed.Id, sut.SelectedShare?.Id);
        Assert.Equal("second", sut.EditShareName);
        AssertPanelHasNoMessage(sut);
        // A deletion shows in the list itself; every other outcome names its share in a toast.
        if (action != "delete")
            AssertToast(ToastType.Success, action == "rename" ? "renamed" : "first");
        CleanupPools();
    }

    /// <summary>A refused action must not look like a problem of the share selected meanwhile, nor vanish.</summary>
    [Theory]
    [InlineData("enabled")]
    [InlineData("hidden")]
    [InlineData("recycle")]
    [InlineData("limits")]
    [InlineData("rename")]
    [InlineData("pool")]
    [InlineData("delete")]
    [InlineData("department")]
    public async Task RefusedAction_WhileAnotherShareIsSelected_IsReportedForItsOwnShare(string action)
    {
        var actor = SeedUser("admin");
        var seeded = SeedPoolShare("first");
        var otherSeed = SeedPoolShare("second");
        var (sut, _) = await LoadAndSelectAsync(seeded, actor);
        var permission = new TaskCompletionSource<bool>();
        _mgmtAuth.Setup(m => m.CanManageShareAsync(It.IsAny<UserContext>(), seeded.Id, It.IsAny<ManagementPermission>()))
            .Returns(permission.Task);

        var running = action switch
        {
            "enabled" => sut.ToggleShareEnabledAsync(),
            "hidden" => sut.ToggleShareHiddenAsync(),
            "recycle" => sut.ToggleRecycleEnabledAsync(),
            "limits" => sut.SaveRecycleLimitsAsync(new RecycleLimits(RecycleLimitMode.Inherit, null, 7)),
            "rename" => sut.RenameShareAsync(),
            "pool" => sut.ChangeStoragePoolAsync(),
            "department" => sut.ChangeDepartmentAsync(),
            _ => sut.DeleteShareAsync(),
        };
        sut.SelectShare(sut.Shares.Single(s => s.Id == otherSeed.Id));
        permission.SetResult(false);

        Assert.False(await running);
        AssertPanelHasNoMessage(sut);
        AssertToast(ToastType.Error, "first");
    }

    [Fact]
    public async Task DepartmentChange_WhileAnotherShareIsSelected_KeepsTheOtherConfirmationOpen()
    {
        var actor = SeedUser("admin");
        var seeded = SeedPoolShare("first");
        var otherSeed = SeedPoolShare("second");
        var (sut, _) = await LoadAndSelectAsync(seeded, actor);
        var permission = new TaskCompletionSource<bool>();
        _mgmtAuth.Setup(m => m.CanManageShareAsync(It.IsAny<UserContext>(), seeded.Id, It.IsAny<ManagementPermission>()))
            .Returns(permission.Task);

        var running = sut.ChangeDepartmentAsync(); // to the department it is already in
        sut.SelectShare(sut.Shares.Single(s => s.Id == otherSeed.Id));
        sut.ShowDepartmentConfirm = true;
        permission.SetResult(true);

        Assert.True(await running);
        Assert.True(sut.ShowDepartmentConfirm);
        AssertPanelHasNoMessage(sut);
    }

    [Fact]
    public async Task DeleteShareAsync_ClickedTwice_RunsOnce()
    {
        var actor = SeedUser("admin");
        var seeded = SeedPoolShare("first");
        var (sut, _) = await LoadAndSelectAsync(seeded, actor);
        var versions = new TaskCompletionSource<int>();
        _versions.Setup(v => v.DeleteShareAsync(seeded.Id)).Returns(versions.Task);

        var first = sut.DeleteShareAsync();
        var busy = sut.IsDeleting;
        var second = sut.DeleteShareAsync();
        versions.SetResult(0);

        Assert.True(await first);
        Assert.False(await second);
        Assert.True(busy);
        Assert.False(sut.IsDeleting);
        _versions.Verify(v => v.DeleteShareAsync(seeded.Id), Times.Once);
    }

    private static void AssertPanelHasNoMessage(ShareListViewModel sut)
    {
        Assert.Null(sut.EditErrorMessage);
        Assert.Null(sut.EditSuccessMessage);
    }

    private void AssertToast(ToastType type, string shareName)
    {
        var toast = Assert.Single(_toasts.Toasts);
        Assert.Equal(type, toast.Type);
        Assert.StartsWith(shareName + ": ", toast.Text);
    }

    private async Task<string?> StateAsync(Guid shareId)
    {
        await using var db = NewContext();
        return await db.ShareDefinitions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == shareId) is { } s
            ? $"{s.Name}|{s.Path}|{s.IsEnabled}|{s.IsShareHidden}|{s.IsRecycleEnabled}|{s.GetRecycleLimits()}"
            : null;
    }
}
