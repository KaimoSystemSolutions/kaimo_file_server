using System.Security.Claims;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Helpers;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.Configuration;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services.Security;
using Kaimo_File_Server.Web.Services.Ui;
using Kaimo_File_Server.Core.Language;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Settings;

/// <summary>The per-user file-service matrix on the settings page.</summary>
public sealed class FileServiceAccessViewModelTests
{
    private readonly User _actor = new(Guid.NewGuid(), "Admin", "admin", "pw", "nt");
    private readonly User _alice = new(Guid.NewGuid(), "Alice", "alice", "pw", "nt");
    private readonly Mock<IUserRepository> _users = new();
    private readonly Mock<IConfigRepository> _config = new();
    private readonly Mock<IManagementAuthService> _mgmtAuth = new();
    private readonly ToastService _toasts = new();

    private FileServiceAccessViewModel Create(bool canManage = true, bool actorIsAdmin = true)
    {
        var authState = new Mock<AuthenticationStateProvider>();
        authState.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], "test"))));
        var actorContext = new UserContext(_actor, [], [], []);
        var contexts = new Mock<IUserContextFactory>();
        contexts.Setup(c => c.CreateByUsernameAsync("admin")).ReturnsAsync(actorContext);
        _mgmtAuth.Setup(m => m.HasGlobalPermissionAsync(actorContext, ManagementPermission.EnableDisableUsers))
            .ReturnsAsync(canManage);

        _users.Setup(u => u.GetAllAsync()).ReturnsAsync([_alice, _actor]);
        var groups = new Mock<IGroupRepository>();
        groups.Setup(g => g.GetMembersAsync(WellKnownGUIDs.GROUP_ADMINS)).ReturnsAsync(actorIsAdmin ? [_actor] : []);
        _config.Setup(c => c.GetIntAsync(ServiceAccessGate.DefaultAccessKey, It.IsAny<int>()))
            .ReturnsAsync((int)(UserServiceAccess.App | UserServiceAccess.Web));

        return new FileServiceAccessViewModel(authState.Object, contexts.Object, _mgmtAuth.Object,
            _users.Object, groups.Object, _config.Object, NullLogger<FileServiceAccessViewModel>.Instance, toasts: _toasts);
    }

    [Fact]
    public async Task Load_ListsUsers_MarksAdmins_AndReadsDefault()
    {
        var vm = Create();
        await vm.LoadAsync();

        Assert.Equal(["Admin", "Alice"], vm.Rows.Select(r => r.Name));
        Assert.True(vm.Rows[0].IsAdmin);
        Assert.False(vm.Rows[1].IsAdmin);
        Assert.Equal(UserServiceAccess.App | UserServiceAccess.Web, vm.DefaultAccess);
    }

    [Fact]
    public async Task Load_WithoutPermission_ShowsNothing()
    {
        var vm = Create(canManage: false);
        await vm.LoadAsync();

        Assert.False(vm.CanManage);
        Assert.Empty(vm.Rows);
    }

    // The matrix is a working copy: a click changes nothing stored, the tab's save banner
    // writes every change at once (DESIGN_SPEC §10.3: one toast for the outcome).
    [Fact]
    public async Task Set_ChangesOnlyTheWorkingCopy()
    {
        var vm = Create();
        await vm.LoadAsync();
        var alice = vm.Rows.Single(r => r.Username == "alice");

        vm.Set(alice, UserServiceAccess.Smb, false);

        _users.Verify(u => u.UpdateServiceAccessAsync(It.IsAny<Guid>(), It.IsAny<UserServiceAccess>()), Times.Never);
        Assert.False(alice.Has(UserServiceAccess.Smb));
        Assert.True(alice.IsChanged(UserServiceAccess.Smb));
        Assert.True(alice.IsRevoked(UserServiceAccess.Smb));
        Assert.False(alice.IsChanged(UserServiceAccess.App));
        Assert.True(vm.HasUnsavedChanges);
        Assert.Equal(1, vm.ChangeCount);
        Assert.Empty(_toasts.Toasts);
    }

    [Fact]
    public async Task Set_BackToTheStoredValue_IsNotAChange()
    {
        var vm = Create();
        await vm.LoadAsync();
        var alice = vm.Rows.Single(r => r.Username == "alice");

        vm.Set(alice, UserServiceAccess.Smb, false);
        vm.Set(alice, UserServiceAccess.Smb, true);

        Assert.False(vm.HasUnsavedChanges);
        Assert.False(alice.IsChanged(UserServiceAccess.Smb));
    }

    [Fact]
    public async Task CountAllowed_CountsTheStoredState()
    {
        var vm = Create();
        await vm.LoadAsync();
        var alice = vm.Rows.Single(r => r.Username == "alice");

        vm.Set(alice, UserServiceAccess.Smb, false);

        Assert.Equal(2, vm.CountAllowed(UserServiceAccess.Smb));
    }

    [Fact]
    public async Task Save_WritesEveryChangedRowAndTheDefault_WithOneToast()
    {
        var vm = Create();
        await vm.LoadAsync();
        var alice = vm.Rows.Single(r => r.Username == "alice");
        var self = vm.Rows.Single(r => r.IsSelf);
        vm.Set(alice, UserServiceAccess.Smb, false);
        vm.Set(self, UserServiceAccess.App, false);
        vm.SetDefault(UserServiceAccess.Smb, true);

        var saved = await vm.SaveAsync();

        Assert.True(saved);
        _users.Verify(u => u.UpdateServiceAccessAsync(_alice.Id, UserServiceAccess.All & ~UserServiceAccess.Smb));
        _users.Verify(u => u.UpdateServiceAccessAsync(_actor.Id, UserServiceAccess.All & ~UserServiceAccess.App));
        _users.Verify(u => u.UpdateServiceAccessAsync(It.IsAny<Guid>(), It.IsAny<UserServiceAccess>()), Times.Exactly(2));
        _config.Verify(c => c.SetAsync(ServiceAccessGate.DefaultAccessKey,
            (int)(UserServiceAccess.App | UserServiceAccess.Web | UserServiceAccess.Smb)));
        Assert.False(vm.HasUnsavedChanges);
        Assert.Equal(1, vm.CountAllowed(UserServiceAccess.Smb));
        var toast = Assert.Single(_toasts.Toasts);
        Assert.Equal(ToastType.Success, toast.Type);
        Assert.Equal(string.Format(Resources.ResourceManager.GetString("Web_ServiceAccess_Saved")!, 3), toast.Text);
    }

    [Fact]
    public async Task Save_WithoutChanges_DoesNothing()
    {
        var vm = Create();
        await vm.LoadAsync();

        Assert.False(await vm.SaveAsync());

        _users.Verify(u => u.UpdateServiceAccessAsync(It.IsAny<Guid>(), It.IsAny<UserServiceAccess>()), Times.Never);
        Assert.Empty(_toasts.Toasts);
    }

    [Fact]
    public async Task Save_Failure_KeepsTheWorkingCopy_AndShowsErrorToast()
    {
        _users.Setup(u => u.UpdateServiceAccessAsync(It.IsAny<Guid>(), It.IsAny<UserServiceAccess>()))
            .ThrowsAsync(new InvalidOperationException("db down"));
        var vm = Create();
        await vm.LoadAsync();
        var alice = vm.Rows.Single(r => r.Username == "alice");
        vm.Set(alice, UserServiceAccess.App, false);

        var saved = await vm.SaveAsync();

        Assert.False(saved);
        Assert.False(alice.Has(UserServiceAccess.App));
        Assert.True(vm.HasUnsavedChanges);
        Assert.NotNull(vm.ErrorMessage);
        Assert.Equal(ToastType.Error, Assert.Single(_toasts.Toasts).Type);
    }

    [Fact]
    public async Task Discard_RestoresTheStoredState()
    {
        var vm = Create();
        await vm.LoadAsync();
        var alice = vm.Rows.Single(r => r.Username == "alice");
        vm.Set(alice, UserServiceAccess.WebDav, false);
        vm.SetDefault(UserServiceAccess.Smb, true);

        vm.Discard();

        Assert.False(vm.HasUnsavedChanges);
        Assert.True(alice.Has(UserServiceAccess.WebDav));
        Assert.False(vm.DefaultAccess.HasFlag(UserServiceAccess.Smb));
    }

    [Fact]
    public async Task SetDefault_IsAChange_AndRevokingIsMarked()
    {
        var vm = Create();
        await vm.LoadAsync();

        vm.SetDefault(UserServiceAccess.App, false);

        Assert.True(vm.IsDefaultChanged(UserServiceAccess.App));
        Assert.True(vm.IsDefaultRevoked(UserServiceAccess.App));
        Assert.False(vm.IsDefaultChanged(UserServiceAccess.Web));
        _config.Verify(c => c.SetAsync(ServiceAccessGate.DefaultAccessKey, It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task RevocationWarnings_ListUsersLosingAccess_PerService()
    {
        var vm = Create();
        await vm.LoadAsync();
        var alice = vm.Rows.Single(r => r.Username == "alice");
        var self = vm.Rows.Single(r => r.IsSelf);
        vm.Set(alice, UserServiceAccess.Smb, false);
        vm.Set(self, UserServiceAccess.Smb, false);
        vm.Set(alice, UserServiceAccess.App, false);

        var warnings = vm.RevocationWarnings();

        var format = Resources.ResourceManager.GetString("Web_ServiceAccess_WarnRevoked")!;
        Assert.Equal(
        [
            string.Format(format, Resources.Web_FileServices_Service_App, "Alice"),
            string.Format(format, Resources.Web_FileServices_Service_Smb, "Admin, Alice"),
        ], warnings);
    }

    [Fact]
    public async Task Set_AdminWebLogin_IsLockedOn()
    {
        var vm = Create();
        await vm.LoadAsync();
        var admin = vm.Rows.Single(r => r.IsAdmin);

        vm.Set(admin, UserServiceAccess.Web, false);

        Assert.True(admin.Has(UserServiceAccess.Web));
        Assert.False(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task Set_OwnWebLogin_IsLocked_EvenForNonAdmins()
    {
        var vm = Create(actorIsAdmin: false);
        await vm.LoadAsync();
        var self = vm.Rows.Single(r => r.Username == "admin");
        Assert.False(self.IsAdmin);
        Assert.True(self.IsSelf);

        vm.Set(self, UserServiceAccess.Web, false);

        Assert.True(self.IsLocked(UserServiceAccess.Web));
        Assert.False(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task Set_OwnOtherServices_AreFree()
    {
        var vm = Create();
        await vm.LoadAsync();
        var self = vm.Rows.Single(r => r.IsSelf);

        vm.Set(self, UserServiceAccess.App, false);
        await vm.SaveAsync();

        Assert.False(self.IsLocked(UserServiceAccess.App));
        _users.Verify(u => u.UpdateServiceAccessAsync(_actor.Id, UserServiceAccess.All & ~UserServiceAccess.App));
    }

    [Fact]
    public async Task Set_WithoutPermission_ChangesNothing()
    {
        var vm = Create();
        await vm.LoadAsync();
        var alice = vm.Rows.Single(r => r.Username == "alice");
        var denied = Create(canManage: false);
        await denied.LoadAsync();

        denied.Set(alice, UserServiceAccess.Smb, false);

        Assert.False(denied.HasUnsavedChanges);
        Assert.True(alice.Has(UserServiceAccess.Smb));
    }

    [Theory]
    [InlineData("Web_ServiceAccess_Saved")]
    [InlineData("Web_ServiceAccess_WarnRevoked")]
    public void ServiceAccessKeys_ExistInBothCultures(string key)
    {
        var en = Resources.ResourceManager.GetString(key, new System.Globalization.CultureInfo("en"));
        var de = Resources.ResourceManager.GetString(key, new System.Globalization.CultureInfo("de"));
        Assert.False(string.IsNullOrWhiteSpace(en));
        Assert.False(string.IsNullOrWhiteSpace(de));
        Assert.NotEqual(en, de);
    }
}
