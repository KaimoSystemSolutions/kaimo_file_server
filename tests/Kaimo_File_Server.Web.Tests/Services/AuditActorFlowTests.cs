using System.Security.Claims;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Services.Auditing;
using Kaimo_File_Server.Web.Services.Auditing;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Moq;
using Xunit;

namespace Kaimo_File_Server.Web.Tests.Services;

/// <summary>Every request and every circuit event runs with its signed-in user as the audit actor.</summary>
public sealed class AuditActorFlowTests
{
    private readonly Guid _userId = Guid.NewGuid();

    private ClaimsPrincipal User(bool signedIn = true) => new(signedIn
        ? new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _userId.ToString()), new Claim(ClaimTypes.Name, "anna")], "test")
        : new ClaimsIdentity());

    [Theory]
    [InlineData("/api/v1/files", SecurityChannel.Api)]
    [InlineData("/dav/projects", SecurityChannel.WebDav)]
    [InlineData("/_blazor", SecurityChannel.Web)]
    public async Task Request_CarriesUserAndChannel(string path, SecurityChannel channel)
    {
        AuditActor? seen = null;
        var context = new DefaultHttpContext { User = User() };
        context.Request.Path = path;

        await new AuditActorMiddleware(async _ => { await Task.Yield(); seen = AuditActor.Current; }).InvokeAsync(context);

        Assert.Equal(new AuditActor(_userId, "anna", channel), seen);
        Assert.Null(AuditActor.Current);
    }

    [Fact]
    public async Task AnonymousRequest_HasNoActor()
    {
        var seen = new AuditActor(null, "unset", null);

        await new AuditActorMiddleware(_ => { seen = AuditActor.Current; return Task.CompletedTask; })
            .InvokeAsync(new DefaultHttpContext { User = User(signedIn: false) });

        Assert.Null(seen);
    }

    // The hub connection may have been opened anonymously or by another user; the circuit's own state counts.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CircuitEvent_CarriesTheUserOfTheCircuit(bool signedIn)
    {
        var auth = new Mock<AuthenticationStateProvider>();
        auth.Setup(a => a.GetAuthenticationStateAsync()).ReturnsAsync(new AuthenticationState(User(signedIn)));
        var seen = new AuditActor(null, "unset", null);
        var handler = new AuditActorCircuitHandler(auth.Object).CreateInboundActivityHandler(_ => { seen = AuditActor.Current; return Task.CompletedTask; });

        using (AuditActor.Use(new AuditActor(Guid.NewGuid(), "hub", SecurityChannel.Web)))
            await handler(null!);

        Assert.Equal(signedIn ? new AuditActor(_userId, "anna", SecurityChannel.Web) : null, seen);
    }
}
