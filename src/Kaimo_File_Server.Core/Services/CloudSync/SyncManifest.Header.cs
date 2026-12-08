using System.Text;
using System.Text.Json;

namespace Kaimo_File_Server.Core.Services.CloudSync;

/// <summary>
/// Reads the header of a persisted push manifest (target, scan time, pending request) from the
/// start of its JSON only: the detail view does so on every render, and a large index can be
/// many megabytes. <see cref="Serialize"/> writes these fields before the paths.
/// </summary>
public sealed partial class SyncManifest
{
    // Comfortably holds the header fields, including a long target, whatever size the index has.
    private const int HeaderPrefixChars = 16 * 1024;

    private static readonly PushManifestHeader EmptyHeader = new(null, null, null);

    /// <summary>
    /// The header of a persisted push manifest. Empty for a plain path list, unreadable JSON or
    /// no manifest; a field missing from the manifest is <c>null</c>.
    /// </summary>
    public static PushManifestHeader ReadPushHeader(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return EmptyHeader;

        var head = json.AsSpan(0, Math.Min(json.Length, HeaderPrefixChars));
        var bytes = new byte[Encoding.UTF8.GetByteCount(head)];
        Encoding.UTF8.GetBytes(head, bytes);
        var reader = new Utf8JsonReader(bytes, isFinalBlock: head.Length == json.Length, state: default);
        string? target = null;
        DateTime? scanned = null, requested = null;
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return EmptyHeader;
            // Stops at the end of the prefix: the paths that follow the header are never read.
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                bool isTarget = reader.ValueTextEquals("target");
                bool isScan = reader.ValueTextEquals("fullScanAtUtc");
                bool isRequest = reader.ValueTextEquals("fullScanRequestedAtUtc");
                if (!reader.Read())
                    break;
                if (isTarget)
                    target = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                else if (isScan)
                    scanned = ReadUtc(ref reader);
                else if (isRequest)
                    requested = ReadUtc(ref reader);
                else if (!reader.TrySkip())
                    break;
            }
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException)
        {
            // Keeps what was read before the damage.
        }
        return new PushManifestHeader(target, scanned, requested);
    }

    /// <summary>
    /// When the last push run that listed the remote started (see <see cref="ReadPushHeader"/>).
    /// <c>null</c> for a plain path list, a manifest without a scan time, or unreadable JSON.
    /// </summary>
    public static DateTime? ReadFullScanAtUtc(string? json) => ReadPushHeader(json).FullScanAtUtc;

    private static DateTime? ReadUtc(ref Utf8JsonReader reader)
        => reader.TokenType == JsonTokenType.String
            ? DateTime.SpecifyKind(reader.GetDateTime().ToUniversalTime(), DateTimeKind.Utc)
            : null;
}
