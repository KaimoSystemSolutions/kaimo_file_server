namespace Kaimo_File_Server.Core.Services.CloudSync;

/// <summary>
/// The fields of a persisted push manifest that describe its index, read without building it
/// (see <see cref="SyncManifest.ReadPushHeader"/>).
/// </summary>
/// <param name="Target">The local/remote pair the index describes; <c>null</c> when none is recorded.</param>
/// <param name="FullScanAtUtc">When the last push run that listed the remote started.</param>
/// <param name="FullScanRequestedAtUtc">When a full check was requested that has not run yet.</param>
public sealed record PushManifestHeader(string? Target, DateTime? FullScanAtUtc, DateTime? FullScanRequestedAtUtc);
