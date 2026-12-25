using Kaimo_File_Server.Web.Services.Auth;
using Kaimo_File_Server.Web.Services.ShareLinks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Kaimo_File_Server.Web.Controllers;

/// <summary>
/// Reads and writes the visitor cookie of a public link (<see cref="PublicVisitorCookie"/>). Same
/// handoff and protection as <see cref="WebSessionController"/>: only a one-time ticket issued by
/// the circuit, posted as JSON by a same-origin HTTPS fetch, can change the cookie.
/// </summary>
[ApiController]
[Route("auth/link")]
[AllowAnonymous]
public sealed class PublicVisitorController(
    PublicVisitorTicketStore tickets,
    PublicVisitorCookie cookie,
    IConfiguration configuration) : ControllerBase
{
    public sealed record VisitorTicketRequest(string Ticket);

    [HttpPost("{linkId:guid}")]
    public IActionResult Sync(Guid linkId, [FromBody] VisitorTicketRequest request)
    {
        Response.Headers.CacheControl = "no-store";
        if (!WebSessionCookie.IsSameOriginFetch(Request, WebSessionCookie.ReadAllowedOrigins(configuration)))
            return StatusCode(StatusCodes.Status403Forbidden);

        if (string.IsNullOrEmpty(request.Ticket) || !tickets.TryConsume(request.Ticket, out var ticket)
            || ticket!.LinkId != linkId)
            return BadRequest();

        var visitor = ticket.Update(cookie.Read(Request, linkId) ?? PublicVisitor.New(linkId));
        cookie.Append(Response, visitor);
        ticket.Result = visitor;
        return NoContent();
    }
}
