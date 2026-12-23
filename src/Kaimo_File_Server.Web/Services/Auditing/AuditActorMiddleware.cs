using System.Security.Claims;
using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Services.Auditing;
using Kaimo_File_Server.Web.Services.Security;

namespace Kaimo_File_Server.Web.Services.Auditing;

/// <summary>
/// Makes the signed-in user of an HTTP request (client API, WebDAV) the audit actor. Runs after the
/// access restriction, where the user is final for every scheme. Events inside a Blazor circuit are
/// covered by <see cref="AuditActorCircuitHandler"/>.
/// </summary>
public sealed class AuditActorMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        using (AuditActor.Use(From(context.User, SecurityMonitorMiddleware.ChannelOf(context.Request.Path))))
            await next(context);
    }

    /// <summary>The actor of a principal; null while nobody is signed in.</summary>
    internal static AuditActor? From(ClaimsPrincipal user, SecurityChannel channel)
        => user.Identity?.IsAuthenticated == true && Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
            ? new AuditActor(id, user.Identity.Name, channel)
            : null;
}
