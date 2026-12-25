using Kaimo_File_Server.Web.Services.Auth;
using Kaimo_File_Server.Web.Services.Uploads;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Kaimo_File_Server.Web.Controllers;

/// <summary>
/// Receives the bytes of a file uploaded through a public upload link. The request decides nothing:
/// its one-time ticket leads to the <see cref="HttpUploadStream"/> of a transfer that the circuit has
/// already checked and reserved, and which reads the body with its size as a hard cap.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/public")]
public sealed class PublicUploadController(HttpUploadTicketStore tickets, IConfiguration configuration) : ControllerBase
{
    public const string TicketHeader = "X-Upload-Ticket";

    // Consumes refuses a form before model binding, which would otherwise read all of it, without a
    // size limit and before the ticket is checked.
    [HttpPost("upload")]
    [Consumes("application/octet-stream")]
    [DisableRequestSizeLimit]
    public async Task<IActionResult> Upload([FromHeader(Name = TicketHeader)] string? ticket)
    {
        Response.Headers.CacheControl = "no-store";
        if (!WebSessionCookie.IsSameOriginFetch(Request, WebSessionCookie.ReadAllowedOrigins(configuration)))
            return StatusCode(StatusCodes.Status403Forbidden);

        if (string.IsNullOrEmpty(ticket) || !tickets.TryConsume(ticket, out var upload))
            return BadRequest();

        // Cancelled or failed: without this the browser would keep sending the rest of the file.
        if (!await upload!.ReceiveAsync(Request.Body))
            HttpContext.Abort();
        return NoContent();
    }
}
