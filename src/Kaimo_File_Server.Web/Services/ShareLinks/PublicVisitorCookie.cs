using System.Security.Cryptography;
using System.Text.Json;
using Kaimo_File_Server.Web.Services.Auth;
using Microsoft.AspNetCore.DataProtection;

namespace Kaimo_File_Server.Web.Services.ShareLinks;

/// <summary>
/// Cookie that makes all tabs of a browser the same visitor of a public link. Hardened like
/// <see cref="WebSessionCookie"/> (HttpOnly, Secure, SameSite=Strict, no Domain); its content is
/// encrypted and authenticated with the web host's Data Protection keys and bound to one link.
///
/// Each link has its own cookie, limited to that link's <see cref="PathFor">sync endpoint</see>:
/// it is sent nowhere else, and a visitor of many links does not fill up the request headers.
/// That path is why the name carries <c>__Secure-</c>; <c>__Host-</c> would force Path=/.
/// </summary>
public sealed class PublicVisitorCookie(IDataProtectionProvider provider, ILogger<PublicVisitorCookie> logger)
{
    public const string Name = "__Secure-kaimo_link";

    /// <summary>How long a visitor is remembered after the last visit.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    private readonly ITimeLimitedDataProtector _protector =
        provider.CreateProtector("Kaimo.ShareLinks.Visitor.v1").ToTimeLimitedDataProtector();

    /// <summary>Sync endpoint and cookie path of a link; browsers compare the path case-sensitively.</summary>
    public static string PathFor(Guid linkId) => $"/auth/link/{linkId:n}";

    /// <summary>The visitor stored for <paramref name="linkId"/>; null without a valid cookie.</summary>
    public PublicVisitor? Read(HttpRequest request, Guid linkId)
    {
        if (request.Cookies[Name] is not { Length: > 0 } value) return null;
        try
        {
            var visitor = JsonSerializer.Deserialize<PublicVisitor>(_protector.Unprotect(value), PublicVisitor.Json);
            return visitor?.LinkId == linkId ? visitor : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            logger.LogDebug("Ignored an invalid or expired visitor cookie of link {LinkId}", linkId);
            return null;
        }
    }

    public void Append(HttpResponse response, PublicVisitor visitor)
    {
        var options = WebSessionCookie.CreateOptions(DateTimeOffset.UtcNow + Lifetime);
        options.Path = PathFor(visitor.LinkId);
        response.Cookies.Append(Name, _protector.Protect(JsonSerializer.Serialize(visitor, PublicVisitor.Json), Lifetime), options);
    }
}
