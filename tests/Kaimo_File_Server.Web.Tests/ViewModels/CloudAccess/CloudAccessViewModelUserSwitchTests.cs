using System.Security.Claims;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security.Credentials;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.ExternalStorage;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.ExternalStorage;
using Kaimo_File_Server.Web.Components.ViewModels;
using Kaimo_File_Server.Web.Services.ExternalStorage;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.CloudAccess;

/// <summary>
/// The view model lives as long as the circuit, which survives a sign-out. Permission checks must
/// therefore use the user signed in now, not the one seen first.
/// </summary>
public sealed class CloudAccessViewModelUserSwitchTests
{
    [Fact]
    public async Task PermissionCheck_AfterAnotherUserSignedIn_UsesTheNewUser()
    {
        var admin = new UserContext(new User(Guid.NewGuid(), "Alice", "alice", "hash", "nt"), [], [], []);
        var other = new UserContext(new User(Guid.NewGuid(), "Bob", "bob", "hash", "nt"), [], [], []);
        var signedIn = "alice";
        var share = new CloudAccessShare { Name = "Cloud", DepartmentId = Guid.NewGuid() };

        var repository = new Mock<ICloudAccessRepository>();
        repository.Setup(x => x.GetShareAsync(share.Id, It.IsAny<CancellationToken>())).ReturnsAsync(share);
        repository.Setup(x => x.GetGrantsAsync(share.Id, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var management = new Mock<IManagementAuthService>();
        management.Setup(x => x.CanManageDepartmentAsync(admin, share.DepartmentId, ManagementPermission.ManageCloudAccess))
            .ReturnsAsync(true);
        var userContexts = new Mock<IUserContextFactory>();
        userContexts.Setup(x => x.CreateByUsernameAsync("alice")).ReturnsAsync(admin);
        userContexts.Setup(x => x.CreateByUsernameAsync("bob")).ReturnsAsync(other);
        var authentication = new Mock<AuthenticationStateProvider>();
        authentication.Setup(x => x.GetAuthenticationStateAsync()).ReturnsAsync(() => new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, signedIn)], "test"))));
        var departments = new Mock<IDepartmentRepository>();
        departments.Setup(x => x.GetDescendantIdsAsync(share.DepartmentId)).ReturnsAsync([]);
        departments.Setup(x => x.GetUsersAsync(share.DepartmentId)).ReturnsAsync([]);
        departments.Setup(x => x.GetGroupsAsync(share.DepartmentId)).ReturnsAsync([]);
        var groups = new Mock<IGroupRepository>();
        groups.Setup(x => x.GetAllAsync()).ReturnsAsync([]);
        var connections = Mock.Of<IStorageConnectionRepository>();
        var vault = Mock.Of<ICredentialVault>();
        var viewModel = new CloudAccessViewModel(
            repository.Object, connections, Mock.Of<ICloudAuthorizationTicketStore>(),
            management.Object, userContexts.Object, authentication.Object, departments.Object,
            Mock.Of<IUserRepository>(), groups.Object, Mock.Of<IShareRepository>(),
            new OneDriveStorageConnectionFactory(
                connections, vault, Mock.Of<IStorageConnectionCredentialLeaseManager>(), Mock.Of<IHttpClientFactory>()),
            NullLogger<CloudAccessViewModel>.Instance);

        await viewModel.LoadShareGrantsAsync(share.Id);
        signedIn = "bob";

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => viewModel.LoadShareGrantsAsync(share.Id));
    }
}
