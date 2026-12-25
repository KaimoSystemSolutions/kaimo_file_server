using System.Security.Claims;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Identity;
using Kaimo_File_Server.Core.Repositories.ExternalStorage;
using Kaimo_File_Server.Core.Repositories.Identity;
using Kaimo_File_Server.Core.Repositories.Shares;
using Kaimo_File_Server.Core.Security.Management;
using Kaimo_File_Server.Core.Services.CloudSync;
using Kaimo_File_Server.Core.Services.ExternalStorage;
using Kaimo_File_Server.Core.Services.File;
using Kaimo_File_Server.Core.Services.Management;
using Kaimo_File_Server.Infrastructure.ExternalStorage.CloudSync;
using Kaimo_File_Server.Web.Components.ViewModels;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.ViewModels.ExternalStorage;

/// <summary>Changing a sync is authorized for the user signed in now, not for the one the page was loaded for.</summary>
public sealed class ExternalStorageSyncViewModelUserSwitchTests
{
    [Fact]
    public async Task Delete_AfterAnotherUserSignedIn_ChecksTheNewUser()
    {
        var admin = new UserContext(new User(Guid.NewGuid(), "Alice", "alice", "hash", "nt"), [], [], []);
        var other = new UserContext(new User(Guid.NewGuid(), "Bob", "bob", "hash", "nt"), [], [], []);
        var signedIn = "alice";
        var share = new ShareDefinition("projects", "/data/projects", isEnabled: true);
        var definition = new SyncDefinition { LocalShareId = share.Id, DisplayName = "Backup" };

        var contexts = new Mock<IUserContextFactory>();
        contexts.Setup(f => f.CreateByUsernameAsync("alice")).ReturnsAsync(admin);
        contexts.Setup(f => f.CreateByUsernameAsync("bob")).ReturnsAsync(other);
        var authState = new Mock<AuthenticationStateProvider>();
        authState.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(() => new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, signedIn)], "test"))));
        var auth = new Mock<IManagementAuthService>();
        auth.Setup(a => a.GetAuthorizedShareIdsAnyAsync(It.IsAny<UserContext>(), It.IsAny<ManagementPermission>()))
            .ReturnsAsync(AuthorizedScopeResult.Unrestricted());
        auth.Setup(a => a.CanManageShareAsync(admin, It.IsAny<Guid>(), It.IsAny<ManagementPermission>())).ReturnsAsync(true);
        var shares = new Mock<IShareRepository>();
        shares.Setup(s => s.GetAllAsync()).ReturnsAsync([share]);
        shares.Setup(s => s.GetByIdAsync(share.Id)).ReturnsAsync(share);
        var syncs = new Mock<ISyncDefinitionRepository>();
        syncs.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        syncs.Setup(s => s.GetAsync(definition.Id, It.IsAny<CancellationToken>())).ReturnsAsync(definition);
        var connections = new Mock<IStorageConnectionRepository>();
        connections.Setup(c => c.GetAllAsync()).ReturnsAsync([]);
        var users = new Mock<IUserRepository>();
        users.Setup(u => u.GetAllAsync()).ReturnsAsync([]);
        var vm = new ExternalStorageSyncViewModel(
            syncs.Object, connections.Object, shares.Object, Mock.Of<ILegacyCloudSyncMigrationService>(),
            auth.Object, contexts.Object, authState.Object, Mock.Of<IFileServiceFactory>(), Mock.Of<ICloudSyncJobRunner>(),
            Mock.Of<IStorageConnectionProviderCatalog>(), Mock.Of<IStorageDirectoryTargetResolver>(),
            Mock.Of<ICloudSyncOperationCoordinator>(), new CloudSyncSchedulerSignal(), users.Object,
            NullLogger<ExternalStorageSyncViewModel>.Instance);
        await vm.LoadAsync();
        Assert.Null(vm.ErrorMessage);
        signedIn = "bob";

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => vm.DeleteAsync(definition.Id));
    }
}
