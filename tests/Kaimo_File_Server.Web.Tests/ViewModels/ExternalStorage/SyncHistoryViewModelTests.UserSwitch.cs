using System.Security.Claims;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Web.Components.ViewModels;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.ExternalStorage;

public partial class SyncHistoryViewModelTests
{
    // ── Every access is checked for the user signed in now, never for the one seen first ──

    [Theory]
    [InlineData("history")]
    [InlineData("deleted")]
    [InlineData("retention")]
    public async Task Access_AfterAnotherUserSignedIn_ChecksTheNewUser(string access)
    {
        _definitionExists = false; // the history of a deleted sync needs global SyncAdmin, like the other two
        var admin = new UserContext(_admin, [], [], []);
        var other = new UserContext(new User(Guid.NewGuid(), "Bob", "bob", "hash", "nt"), [], [], []);
        var signedIn = _admin.Username;
        var contexts = new Mock<IUserContextFactory>();
        contexts.Setup(f => f.CreateByUsernameAsync(_admin.Username)).ReturnsAsync(admin);
        contexts.Setup(f => f.CreateByUsernameAsync("bob")).ReturnsAsync(other);
        var authState = new Mock<AuthenticationStateProvider>();
        authState.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(() => new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, signedIn)], "test"))));
        _auth.Setup(a => a.HasGlobalPermissionAsync(other, ManagementPermission.SyncAdmin)).ReturnsAsync(false);
        _store.Setup(s => s.ListDeletedSyncsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var vm = new SyncHistoryViewModel(
            _store.Object, _definitions.Object, _auth.Object, contexts.Object, authState.Object,
            _users.Object, _shares.Object, _config.Object, NullLogger<SyncHistoryViewModel>.Instance);
        await vm.LoadDeletedAsync();
        Assert.False(vm.IsDenied);
        signedIn = "bob";

        await (access switch
        {
            "history" => vm.LoadAsync(_definition.Id),
            "deleted" => vm.LoadDeletedAsync(),
            _ => vm.SaveRetentionAsync(),
        });

        Assert.True(vm.IsDenied);
        _config.Verify(c => c.SetAsync(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }
}
