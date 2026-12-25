namespace Kaimo_File_Server.Web.Services.ShareLinks;

/// <summary>
/// One read-and-update of the visitor cookie, handed from the circuit (which cannot access cookies)
/// to the sync endpoint (which can). The endpoint applies <see cref="Update"/> to the stored visitor
/// and leaves the outcome in <see cref="Result"/> for the circuit; neither ever reaches script.
/// </summary>
public sealed class PublicVisitorTicket(Guid linkId, Func<PublicVisitor, PublicVisitor> update)
{
    public Guid LinkId { get; } = linkId;
    public Func<PublicVisitor, PublicVisitor> Update { get; } = update;
    public PublicVisitor? Result { get; set; }
}

/// <summary>Short-lived, single-use ticket store for the visitor cookie (see <see cref="OneTimeTicketStore{TTicket}"/>).</summary>
public sealed class PublicVisitorTicketStore() : OneTimeTicketStore<PublicVisitorTicket>(TimeSpan.FromSeconds(30));
