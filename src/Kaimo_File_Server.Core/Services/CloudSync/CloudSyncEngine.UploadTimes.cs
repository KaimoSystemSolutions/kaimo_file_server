namespace Kaimo_File_Server.Core.Services.CloudSync;

/// <summary>
/// Uploads to a server that ignores the time sent with an upload (e.g. WebDAV servers that know
/// neither X-OC-Mtime nor Win32LastModifiedTime): the uploaded file is listed with the server's own time. A two-way run (or a pull after a change of
/// the mode) would download it again, and a push would skip a local edit older than that time. The
/// time the server reports is remembered in the manifest (<see cref="SyncManifest.UploadTimes"/>);
/// as long as it is unchanged, the remote copy counts as old as the local content that was uploaded.
/// </summary>
internal sealed partial class CloudSyncEngine
{
    // A younger file proves nothing: the server's upload time is about the same as its own time.
    private static readonly TimeSpan MinimumAgeToTrustTimes = TimeSpan.FromMinutes(10);

    // Set once the server was seen to keep an uploaded time: the other uploads need no check.
    // ponytail: one answer stands for the whole run; check per folder if a server ever mixes both.
    private bool _remoteKeepsTimes;

    /// <summary>
    /// Asks right after an upload which time the server gave the file. The size must match too: another
    /// client may have replaced the file in between. Best-effort: without an answer the next run
    /// compares the times as listed.
    /// </summary>
    /// <param name="modifiedAt">
    /// The time the file was listed with. If it was saved again before its upload, the local file is
    /// newer than this record, so the next run uploads it once more instead of overwriting it.
    /// </param>
    /// <param name="size">The size that was sent.</param>
    private async Task RememberUploadTimeAsync(string localChild, string remoteChild, DateTime modifiedAt, long size)
    {
        _newManifest.ForgetUploadTime(localChild);
        if (_remoteKeepsTimes)
            return;

        try
        {
            if (await _remote.TryGetFileAsync(remoteChild, _cancellationToken) is not { } uploaded
                || uploaded.Size != size)
                return;
            if (CompareModifiedTime(modifiedAt, size, uploaded.ModifiedAt, size) != 0)
                _newManifest.RecordUploadTime(localChild, size, modifiedAt, uploaded.ModifiedAt);
            else
                _remoteKeepsTimes = DateTime.UtcNow - modifiedAt > MinimumAgeToTrustTimes;
        }
        catch (Exception) when (!_cancellationToken.IsCancellationRequested)
        {
            // The file is uploaded; at worst it is downloaded once more.
        }
    }

    /// <summary>
    /// The time to compare a remote file by: the local time it was uploaded with while it is still
    /// that upload, else the listed one. A record that still applies is kept for the next run.
    /// </summary>
    private DateTime RemoteContentTime(string localChild, CloudItemMeta remote)
    {
        if (_uploadTimes?.UploadedLocalTime(localChild, remote.Size, remote.ModifiedAt) is not { } uploadedAs)
            return remote.ModifiedAt;
        _newManifest.RecordUploadTime(localChild, remote.Size, uploadedAs, remote.ModifiedAt);
        return uploadedAs;
    }

    /// <summary>Keeps the record of a file whose folder an indexed push does not list.</summary>
    private void KeepUploadTime(string localChild)
    {
        if (_uploadTimes?.UploadTimes.TryGetValue(localChild, out var known) == true)
            _newManifest.RecordUploadTime(localChild, known.Size,
                new DateTime(known.LocalTicks, DateTimeKind.Utc), new DateTime(known.RemoteTicks, DateTimeKind.Utc));
    }
}
