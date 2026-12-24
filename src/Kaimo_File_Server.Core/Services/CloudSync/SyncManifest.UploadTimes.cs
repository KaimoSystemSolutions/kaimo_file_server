namespace Kaimo_File_Server.Core.Services.CloudSync;

// Two-way and push: files the server lists with another time than the one sent with their upload.
public sealed partial class SyncManifest
{
    private readonly Dictionary<string, (long Size, long LocalTicks, long RemoteTicks)> _uploadTimes =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Uploaded files whose server did not keep the source time: size, local modification time and
    /// the time the server reports instead (UTC ticks) per file path.
    /// </summary>
    public IReadOnlyDictionary<string, (long Size, long LocalTicks, long RemoteTicks)> UploadTimes => _uploadTimes;

    /// <summary>Records which time the server gave a file that was uploaded with another one.</summary>
    /// <remarks>
    /// Leaves <see cref="Paths"/> alone: those are the baseline for deletions, which an interrupted
    /// run must not extend (see <see cref="KeepUploadTimes"/>).
    /// </remarks>
    public void RecordUploadTime(string path, long size, DateTime localUtc, DateTime remoteUtc)
        => _uploadTimes[path] = (size, localUtc.Ticks, remoteUtc.Ticks);

    /// <summary>Drops the record once the remote or the local copy holds other content.</summary>
    public void ForgetUploadTime(string path) => _uploadTimes.Remove(path);

    /// <summary>
    /// The local modification time of the content behind a listed remote file, or <c>null</c> when
    /// it is not exactly the file that was uploaded.
    /// </summary>
    public DateTime? UploadedLocalTime(string path, long remoteSize, DateTime remoteUtc)
        => _uploadTimes.TryGetValue(path, out var known) && known.Size == remoteSize && known.RemoteTicks == remoteUtc.Ticks
            ? new DateTime(known.LocalTicks, DateTimeKind.Utc)
            : null;

    /// <summary>
    /// True when only interrupted runs have written this manifest (see <see cref="KeepUploadTimes"/>):
    /// it then says nothing about which files exist on both sides.
    /// </summary>
    public bool HasNoCompletedRun => Paths.Count == 0 && _uploadTimes.Count > 0;

    /// <summary>
    /// The persisted manifest with the upload times an interrupted run got to; without them the next
    /// run would download everything that run uploaded. Paths and push index stay those of the last
    /// completed run: a partial list would pass for deletions, e.g. after a first run was stopped
    /// to correct its remote folder.
    /// </summary>
    public static string? KeepUploadTimes(string? json, SyncManifest interrupted)
    {
        var manifest = Deserialize(json) ?? new SyncManifest();
        bool changed = false;
        // Files the run dealt with: their older record is replaced or no longer applies (pulled).
        foreach (string path in interrupted.Paths)
            changed |= manifest._uploadTimes.Remove(path);
        foreach (var (path, known) in interrupted._uploadTimes)
        {
            manifest._uploadTimes[path] = known;
            changed = true;
        }
        return changed ? manifest.Serialize() : json;
    }
}
