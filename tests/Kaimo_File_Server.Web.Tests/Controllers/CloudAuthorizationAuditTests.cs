using System.Net;
using System.Text;
using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Domain.Auditing;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Security.Credentials;
using Kaimo_File_Server.Infrastructure.Auditing;
using Kaimo_File_Server.Infrastructure.ExternalStorage.Dropbox;
using Kaimo_File_Server.Infrastructure.Repositories.ExternalStorage;
using Kaimo_File_Server.Web.Controllers;
using Kaimo_File_Server.Web.Services.ExternalStorage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Controllers;

/// <summary>
/// The requests that finish a OneDrive or Dropbox sign-in are anonymous. The audit log still names
/// the user who started it, also when nothing but the stored credential changes.
/// </summary>
public sealed class CloudAuthorizationAuditTests : DatabaseTestBase
{
    // Answers the token exchange, the account and the folder listing of both providers.
    private const string ProviderResponse = """
        {"access_token":"a","expires_in":3600,"name":{"display_name":"Anna"},"email":"anna@example.test",
         "displayName":"Anna","mail":"anna@example.test","entries":[],"has_more":false}
        """;

    [Theory]
    [InlineData("dropbox", true)]
    [InlineData("dropbox", false)]
    [InlineData("onedrive", true)]
    [InlineData("onedrive", false)]
    public async Task RenewedSignIn_IsRecordedUnderTheUserWhoStartedIt(string provider, bool providerReachable)
    {
        var admin = SeedUser("admin");
        var connection = await SeedConnectionAsync(provider,
            providerReachable ? StorageConnectionState.Ready : StorageConnectionState.Degraded);
        var tickets = new CloudAuthorizationTicketStore(DbFactory, TimeProvider.System);
        var ticket = await tickets.IssueAsync(connection.Id, "", $"{provider}-access", admin.Id);

        await FinishSignInAsync(provider, connection.Id, ticket, tickets, providerReachable);

        await using var db = NewContext();
        var entry = Assert.Single(await db.AuditEntries.ToListAsync());
        Assert.Equal((admin.Id, "admin", SecurityChannel.Web), (entry.ActorUserId, entry.ActorName, entry.Channel));
        Assert.Equal((AuditAction.Changed, AuditTargetType.StorageConnection, "Cloud"), (entry.Action, entry.TargetType, entry.TargetName));
        Assert.Equal("EncryptedCredentialPayload: ***", entry.After);
    }

    private async Task<StorageConnection> SeedConnectionAsync(string provider, StorageConnectionState state)
    {
        var connection = new StorageConnection
        {
            Name = "Cloud", ProviderId = provider, State = state, EncryptedCredentialPayload = "cipher-old",
            AccountDisplayName = "Anna", AccountEmail = "anna@example.test",
        };
        await using var db = NewContext();
        db.StorageConnections.Add(connection);
        await db.SaveChangesAsync();
        return connection;
    }

    private async Task FinishSignInAsync(
        string provider, Guid connectionId, string ticket, ICloudAuthorizationTicketStore tickets, bool providerReachable)
    {
        var connections = new StorageConnectionRepository(FactoryWith(new AdminAuditInterceptor()));
        var vault = new Mock<ICredentialVault>();
        vault.Setup(v => v.Protect(It.IsAny<It.IsAnyType>(), It.IsAny<CredentialContext>())).Returns("cipher-new");
        var http = new Mock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new ProviderStub(providerReachable)));

        if (provider == "dropbox")
        {
            var authorization = new Mock<IDropboxAuthorizationService>();
            authorization.Setup(a => a.CompleteAsync("session", "code"))
                .ReturnsAsync(DropboxAuthorizationResult.Completed(connectionId, ticket, "refresh", "scope"));
            await new CloudAccessDropboxController(connections, vault.Object, tickets, authorization.Object,
                DropboxIdentityConfiguration.Create("testkey"), http.Object,
                NullLogger<CloudAccessDropboxController>.Instance).Submit("session", "code");
        }
        else
        {
            var authorization = new Mock<IOneDriveDeviceAuthorizationService>();
            authorization.Setup(a => a.PollAsync("session"))
                .ReturnsAsync(OneDriveDevicePollResult.Completed(connectionId, "", ticket, "refresh", "scope"));
            // The services only the download endpoint needs are left out.
            await new CloudAccessOneDriveController(null!, connections, vault.Object, tickets, authorization.Object,
                new OneDriveStorageConnectionFactory(connections, vault.Object, null!, http.Object),
                null!, null!, null!, null!,
                NullLogger<CloudAccessOneDriveController>.Instance).DeviceStatus("session");
        }
    }

    private sealed class ProviderStub(bool reachable) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(reachable
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ProviderResponse, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
    }
}
