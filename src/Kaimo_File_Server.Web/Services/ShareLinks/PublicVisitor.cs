using System.Text.Encodings.Web;
using System.Text.Json;
using Kaimo_File_Server.Core.Domain;

namespace Kaimo_File_Server.Web.Services.ShareLinks;

/// <summary>
/// What a browser remembers about its visit to one public link (stored in <see cref="PublicVisitorCookie"/>),
/// so every tab is the same visitor.
/// </summary>
/// <param name="LinkId">The link this belongs to; a visitor is never carried over to another link.</param>
/// <param name="VisitorId">Random id of the visitor ("link accessed" is notified once per visitor and visit).</param>
/// <param name="Folder">The folder of the name the visitor entered on a link with <see cref="ShareLink.RequireUploaderName"/>.</param>
/// <param name="UnlockedPassword">Hash of the link's password hash the visitor unlocked; a new password locks again.</param>
/// <param name="UnlockedUntil">End of that unlock.</param>
/// <param name="Uploads">Names of the files uploaded last, newest first; only shown to the visitor again.</param>
public sealed record PublicVisitor(
    Guid LinkId, Guid VisitorId, string? Folder = null, string? UnlockedPassword = null, DateTimeOffset? UnlockedUntil = null,
    IReadOnlyList<string>? Uploads = null)
{
    /// <summary>How long a password unlock is remembered; same as the default web login session.</summary>
    public static readonly TimeSpan UnlockLifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// Space for <see cref="Uploads"/> in the cookie, enough for about 40 names. Browsers drop a cookie
    /// above 4 KB, and nginx by default refuses response headers above 4 KB in total.
    /// </summary>
    public const int MaxUploadsBytes = 1000;

    /// <summary>How the visitor is stored; unlike the default it does not write "ü" as "\u00FC".</summary>
    public static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static PublicVisitor New(Guid linkId) => new(linkId, Guid.NewGuid());

    /// <summary>Remembers that the visitor entered the current password of <paramref name="link"/>.</summary>
    public PublicVisitor Unlock(ShareLink link, DateTimeOffset now)
        => this with { UnlockedPassword = Fingerprint(link), UnlockedUntil = now + UnlockLifetime };

    public bool HasUnlocked(ShareLink link, DateTimeOffset now)
        => link.PasswordHash is not null && link.Id == LinkId
           && UnlockedUntil > now && UnlockedPassword == Fingerprint(link);

    /// <summary>Remembers uploaded files, given in upload order; the oldest ones make room.</summary>
    public PublicVisitor AddUploads(IEnumerable<string> names)
    {
        var bytes = 0;
        return this with
        {
            Uploads = names.Reverse().Concat(Uploads ?? []).Distinct()
                .TakeWhile(name => (bytes += JsonSerializer.SerializeToUtf8Bytes(name, Json).Length + 1) <= MaxUploadsBytes)
                .ToArray(),
        };
    }

    private static string? Fingerprint(ShareLink link)
        => link.PasswordHash is null ? null : ShareLink.HashToken(link.PasswordHash);
}
