namespace Kaimo_File_Server.SmbBridge.Services;

/// <summary>
/// Remembers the Samba version the bridge last stored (or found already stored), so the config
/// pull, which repeats every few seconds, does not read the database just to find the reported
/// version unchanged. Registered as a singleton; the gRPC service itself is created per call.
/// A version changed in the database by anything other than this bridge is only noticed after a
/// bridge restart, which is acceptable for a purely informational value.
/// </summary>
public sealed class ReportedSambaVersionCache
{
    private volatile string? _stored;

    /// <summary>True when <paramref name="version"/> is known to be the stored value.</summary>
    public bool IsStored(string version) => string.Equals(_stored, version, StringComparison.Ordinal);

    /// <summary>Records <paramref name="version"/> as the value now in the database.</summary>
    public void Remember(string version) => _stored = version;
}
