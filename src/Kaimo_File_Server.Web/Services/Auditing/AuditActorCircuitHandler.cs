using Kaimo_File_Server.Core.Security;
using Kaimo_File_Server.Core.Services.Auditing;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace Kaimo_File_Server.Web.Services.Auditing;

/// <summary>
/// Makes the user of a Blazor circuit the audit actor of everything a UI event starts. Read per
/// event, because a circuit outlives sign-in and sign-out.
/// </summary>
public sealed class AuditActorCircuitHandler(AuthenticationStateProvider authState) : CircuitHandler
{
    public override Func<CircuitInboundActivityContext, Task> CreateInboundActivityHandler(Func<CircuitInboundActivityContext, Task> next)
        => async context =>
        {
            var user = (await authState.GetAuthenticationStateAsync()).User;
            using (AuditActor.Use(AuditActorMiddleware.From(user, SecurityChannel.Web)))
                await next(context);
        };
}
