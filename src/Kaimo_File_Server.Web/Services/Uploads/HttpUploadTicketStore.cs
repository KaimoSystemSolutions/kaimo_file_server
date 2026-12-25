namespace Kaimo_File_Server.Web.Services.Uploads;

/// <summary>
/// Single-use tickets that connect an upload request to the <see cref="HttpUploadStream"/> waiting for
/// it. A buffering reverse proxy passes the request on only once it holds the whole file, so the
/// lifetime covers a slow upload; a stream that is closed withdraws its ticket at once.
/// </summary>
public sealed class HttpUploadTicketStore() : OneTimeTicketStore<HttpUploadStream>(TimeSpan.FromHours(24));
