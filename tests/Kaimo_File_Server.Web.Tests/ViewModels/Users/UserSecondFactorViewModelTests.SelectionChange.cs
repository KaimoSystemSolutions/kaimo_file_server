using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Security.Authentication;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.Repositories.Identity;
using Kaimo_File_Server.Infrastructure.Services.Identity;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services.Auth;
using Kaimo_File_Server.Web.Services.Security;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.Users;

/// <summary>
/// The user list stays usable while an action runs. The action must finish for the user it was
/// started (and authorized) for, and its result must not appear in the panel of another user.
/// </summary>
public partial class UserSecondFactorViewModelTests
{
    [Fact]
    public async Task Reset_WhileAnotherUserIsSelected_ResetsOnlyTheConfirmedUser()
    {
        var first = await SeedEnrolledUserAsync("erika");
        var second = await SeedEnrolledUserAsync("bernd");
        AllowReset(first).ReturnsAsync(true);
        AllowReset(second).ReturnsAsync(true);
        var vm = Vm(SeedUser("admin"));
        await vm.LoadAsync(first);
        var permission = new TaskCompletionSource<bool>();
        AllowReset(first).Returns(permission.Task);

        var reset = vm.ResetAsync();
        await vm.LoadAsync(second);
        vm.ConfirmingReset = true; // the dialog now asks about the second user
        permission.SetResult(true);
        await reset;

        Assert.False(await IsEnrolledAsync(first));
        Assert.True(await IsEnrolledAsync(second));
        Assert.True(vm.Status!.IsEnrolled);
        Assert.True(vm.CanReset);
        Assert.True(vm.ConfirmingReset);
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public async Task Reset_WhileAUserWithoutAFactorIsSelected_StillResetsTheConfirmedUser()
    {
        var first = await SeedEnrolledUserAsync("erika");
        var second = SeedUser("bernd");
        AllowReset(first).ReturnsAsync(true);
        var admin = SeedUser("admin");
        var actor = new TaskCompletionSource<AuthenticationState>();
        var vm = VmWithPendingActor(admin, actor.Task, readyCalls: 1);
        await vm.LoadAsync(first);

        var reset = vm.ResetAsync();
        await vm.LoadAsync(second);
        actor.SetResult(await AuthStateFor(admin.Username).GetAuthenticationStateAsync());
        await reset;

        Assert.False(await IsEnrolledAsync(first));
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public async Task Disable_WhileAnotherUserIsSelected_FinishesForTheOwnAccount()
    {
        var own = SeedUser("erika");
        ArrangePassword(own);
        var setup = Vm(own);
        await setup.LoadAsync(own);
        var secret = await SetUpAsync(setup);
        var second = await SeedEnrolledUserAsync("bernd");
        var actor = new TaskCompletionSource<AuthenticationState>();
        var vm = VmWithPendingActor(own, actor.Task, readyCalls: 1);
        await vm.LoadAsync(own);
        vm.StartDisable();
        vm.Code = Code(secret);

        var disable = vm.SubmitCodeAsync();
        await vm.LoadAsync(second);
        actor.SetResult(await AuthStateFor(own.Username).GetAuthenticationStateAsync());
        await disable;

        Assert.False(await IsEnrolledAsync(own));
        Assert.True(await IsEnrolledAsync(second));
        Assert.True(vm.Status!.IsEnrolled);
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public async Task BeginSetup_WhileAnotherUserIsSelected_ShowsNoQrCodeThere()
    {
        var own = SeedUser("erika");
        var second = SeedUser("bernd");
        var password = new TaskCompletionSource<LoginResult>();
        _login.Setup(l => l.AuthenticateAsync(own.Username, Password, It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(password.Task);
        var vm = Vm(own);
        await vm.LoadAsync(own);
        vm.StartSetup();
        vm.Password = Password;

        var begin = vm.BeginSetupAsync();
        await vm.LoadAsync(second);
        password.SetResult(LoginResult.ForSuccess(new UserContext(own, [], [], [])));
        await begin;

        Assert.Null(vm.Enrollment);
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public async Task Load_FinishingAfterTheNextOne_DoesNotReplaceItsState()
    {
        var first = await SeedEnrolledUserAsync("erika");
        var second = SeedUser("bernd");
        AllowReset(first).ReturnsAsync(true);
        var admin = SeedUser("admin");
        var actor = new TaskCompletionSource<AuthenticationState>();
        var vm = VmWithPendingActor(admin, actor.Task, readyCalls: 0);

        var slow = vm.LoadAsync(first);
        await vm.LoadAsync(second);
        actor.SetResult(await AuthStateFor(admin.Username).GetAuthenticationStateAsync());
        await slow;

        Assert.False(vm.Status!.IsEnrolled);
        Assert.False(vm.CanReset);
    }

    private Moq.Language.Flow.ISetup<IManagementAuthService, Task<bool>> AllowReset(User user)
        => _mgmt.Setup(m => m.CanManageUserAsync(It.IsAny<UserContext>(), user.Id, ManagementPermission.ResetSecondFactor));

    private async Task<User> SeedEnrolledUserAsync(string username)
    {
        var user = SeedUser(username);
        ArrangePassword(user);
        var self = Vm(user);
        await self.LoadAsync(user);
        await SetUpAsync(self);
        return user;
    }

    private async Task<bool> IsEnrolledAsync(User user)
        => await new SecondFactorRepository(DbFactory).GetAsync(user.Id) is not null;

    /// <summary>The signed-in user is known at once, except for the one call after <paramref name="readyCalls"/>.</summary>
    private UserSecondFactorViewModel VmWithPendingActor(User actor, Task<AuthenticationState> pending, int readyCalls)
    {
        var ready = AuthStateFor(actor.Username);
        var calls = 0;
        var authState = new Mock<AuthenticationStateProvider>();
        authState.Setup(a => a.GetAuthenticationStateAsync())
            .Returns(() => calls++ == readyCalls ? pending : ready.GetAuthenticationStateAsync());
        return new(authState.Object, new UserContextFactory(DbFactory), _mgmt.Object, Service(), _login.Object,
            new ClientConnectionInfo(), NullLogger<UserSecondFactorViewModel>.Instance);
    }
}
