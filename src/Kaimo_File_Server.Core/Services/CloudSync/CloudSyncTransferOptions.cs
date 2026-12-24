using Kaimo_File_Server.Core.Domain;
using Kaimo_File_Server.Core.Helpers;

namespace Kaimo_File_Server.Core.Services.CloudSync;

/// <summary>Runtime helpers for applying one mapping's persisted transfer constraints.</summary>
public sealed class CloudSyncTransferOptions
{
    private readonly CloudSyncAdvancedSettings _settings;

    public CloudSyncTransferOptions(
        CloudSyncAdvancedSettings? settings,
        bool honorRecycleBin = false)
    {
        _settings = settings?.Clone() ?? new CloudSyncAdvancedSettings();
        HonorRecycleBin = honorRecycleBin;
    }

    /// <summary>
    /// Propagate deletions in two-way mode instead of restoring the missing item.
    /// Mirrors <see cref="CloudSyncAdvancedSettings.SyncDeletions"/>.
    /// </summary>
    public bool SyncDeletions => _settings.SyncDeletions;

    /// <summary>Push only: mirror deletions to the remote. Mirrors <see cref="CloudSyncAdvancedSettings.PushMirror"/>.</summary>
    public bool PushMirror => _settings.PushMirror;

    /// <summary>
    /// When a deletion is applied to the local endpoint, route it through the
    /// share's recycle bin so the file stays recoverable. Set from the share's
    /// <c>IsRecycleEnabled</c> flag; the remote endpoint has no Kaimo recycle bin.
    /// </summary>
    public bool HonorRecycleBin { get; }

    /// <summary>
    /// Optional change log of this run. Carried here instead of a new
    /// <see cref="ICloudConnection.SyncAsync"/> parameter so the provider contract stays unchanged.
    /// </summary>
    public SyncRunRecorder? Recorder { get; init; }

    /// <summary>
    /// Push with <see cref="PushMirror"/> only: how many files the previous run to the
    /// same target left on the remote, also when its index is no longer trusted for skipping.
    /// The baseline of the mass-deletion guard; 0 when unknown.
    /// </summary>
    public int PushMirrorKnownFiles { get; init; }

    /// <summary>
    /// The previous run's manifest as the source of <see cref="SyncManifest.UploadTimes"/>, also when
    /// a push does not trust it as an index. <c>null</c> = use the manifest passed to the run.
    /// </summary>
    public SyncManifest? UploadTimes { get; init; }

    /// <summary>
    /// Receives what a cancelled or failed run had recorded so far, before its exception leaves the
    /// engine. Only good for <see cref="SyncManifest.KeepUploadTimes"/>: it does not describe the
    /// whole tree, so it is neither a deletion baseline nor a push index.
    /// </summary>
    public Action<SyncManifest>? Interrupted { get; init; }

    public bool ShouldSkip(string name, long size)
    {
        if (_settings.MaxFileSizeBytes is > 0 and var maximum && size > maximum)
            return true;

        string extension = Path.GetExtension(name);
        return extension.Length > 0 && (_settings.ExcludedExtensions ?? []).Contains(extension);
    }

    public Stream LimitUpload(Stream stream) => RateLimitedStream.Wrap(stream, _settings.MaxUploadBytesPerSecond);
    public Stream LimitDownload(Stream stream) => RateLimitedStream.Wrap(stream, _settings.MaxDownloadBytesPerSecond);
}
