using Microsoft.JSInterop;

namespace Kaimo_File_Server.Web.Services.ShareLinks;

/// <summary>
/// Circuit side of the visitor cookie: has the page post a one-time ticket to
/// <see cref="Controllers.PublicVisitorController"/> and returns the visitor stored in the browser.
/// Without a usable cookie (blocked, plain HTTP) the visitor lives as long as the page.
/// </summary>
public sealed class PublicVisitorSession(PublicVisitorTicketStore tickets, IJSRuntime js)
{
    private PublicVisitor? _current;

    /// <summary>
    /// Reads the browser's visitor of a link and applies <paramref name="update"/> to it. The update
    /// sees what other tabs stored meanwhile, so it must keep whatever it does not mean to replace.
    /// </summary>
    public async Task<PublicVisitor> SyncAsync(Guid linkId, Func<PublicVisitor, PublicVisitor>? update = null)
    {
        update ??= visitor => visitor;
        var ticket = new PublicVisitorTicket(linkId, update);
        try
        {
            await js.InvokeAsync<bool>("kaimoSession.post",
                PublicVisitorCookie.PathFor(linkId), new { ticket = tickets.Issue(ticket) });
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException
                                       or OperationCanceledException or InvalidOperationException)
        {
            // Falls back to the visitor of this page below.
        }

        return _current = ticket.Result
            ?? update(_current?.LinkId == linkId ? _current : PublicVisitor.New(linkId));
    }
}
