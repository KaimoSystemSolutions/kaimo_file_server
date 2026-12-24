using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kaimo_File_Server.Core.Services.CloudSync;

/// <summary>
/// Snapshot of the share-relative paths that existed on both endpoints after a sync run.
/// Two-way runs use it to tell a genuine new item ("was not here last time") apart from a
/// deletion ("was here last time, now gone on one side"); the file browser uses it to tell
/// remote-backed items from local-only ones.
/// Push runs additionally record the push index: the local size and modification time of
/// every file known to be on the remote, plus the <see cref="Target"/> it describes. The next
/// push run skips the remote listing of every folder whose local entries all still match it.
/// Two-way and push runs additionally record <see cref="UploadTimes"/>; pull runs keep them.
/// </summary>
public sealed partial class SyncManifest
{
    /// <summary>
    /// How long a push may trust its index before a full run (with remote listings) is due, when
    /// the sync configures no interval of its own
    /// (see <see cref="Kaimo_File_Server.Core.Domain.CloudSyncAdvancedSettings.PushVerifyIntervalHours"/>).
    /// The full run catches what the index cannot see: changes made directly on the remote.
    /// </summary>
    public static readonly TimeSpan PushFullScanInterval =
        TimeSpan.FromHours(Kaimo_File_Server.Core.Domain.CloudSyncAdvancedSettings.DefaultPushVerifyIntervalHours);

    private readonly Dictionary<string, (long Size, long ModifiedTicks)> _files =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Paths are compared case-insensitively to match the reconciliation engine,
    /// which keys both endpoints' listings with <see cref="StringComparer.OrdinalIgnoreCase"/>.
    /// </summary>
    public HashSet<string> Paths { get; }

    /// <summary>The push index: local size and modification time (UTC ticks) per file path.</summary>
    public IReadOnlyDictionary<string, (long Size, long ModifiedTicks)> Files => _files;

    /// <summary>The local/remote pair the push index describes; an index for another pair is ignored.</summary>
    public string? Target { get; set; }

    /// <summary>When the last push run that listed the remote side started.</summary>
    public DateTime? FullScanAtUtc { get; set; }

    /// <summary>
    /// When "Run full check" asked for the next push run to list the remote completely; while
    /// set, the index is not trusted. <see cref="FullScanAtUtc"/> keeps the last completed check.
    /// </summary>
    public DateTime? FullScanRequestedAtUtc { get; set; }

    public SyncManifest()
        => Paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public SyncManifest(IEnumerable<string> paths)
        => Paths = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);

    /// <summary>True when the previous run recorded this exact share-relative path.</summary>
    public bool Contains(string path) => Paths.Contains(path);

    /// <summary>Records a file present on the remote with the local size and time it was synced at.</summary>
    public void RecordFile(string path, long size, DateTime modifiedUtc)
    {
        Paths.Add(path);
        _files[path] = (size, modifiedUtc.Ticks);
    }

    /// <summary>True when the index holds this file with exactly this size and modification time.</summary>
    public bool IsUnchangedFile(string path, long size, DateTime modifiedUtc)
        => _files.TryGetValue(path, out var known) && known.Size == size && known.ModifiedTicks == modifiedUtc.Ticks;

    /// <summary>
    /// The manifest when a push run to <paramref name="target"/> may trust it as its index:
    /// built for that pair, no full check requested, and the periodic full scan is not yet due.
    /// Otherwise <c>null</c>.
    /// </summary>
    /// <param name="fullScanInterval">
    /// How long the index may be trusted after the last full scan; <c>null</c> means
    /// <see cref="PushFullScanInterval"/>.
    /// </param>
    public static SyncManifest? UsablePushIndex(
        SyncManifest? manifest, string target, DateTime nowUtc, TimeSpan? fullScanInterval = null)
        => manifest is { Target: { } built, FullScanAtUtc: { } scanned, FullScanRequestedAtUtc: null }
           && built == target
           && nowUtc >= scanned
           && nowUtc - scanned < (fullScanInterval ?? PushFullScanInterval)
            ? manifest
            : null;

    /// <summary>
    /// The persisted manifest marked so that the next push run does not trust the index and
    /// lists the remote completely (see <see cref="FullScanRequestedAtUtc"/>); the index and the
    /// last scan time are kept. A newer request replaces an older one. <c>null</c> when there is
    /// no readable manifest (the next run is a full one anyway).
    /// </summary>
    /// <param name="requestedAtUtc">When the check was requested; <c>null</c> means now.</param>
    public static string? RequestFullScan(string? json, DateTime? requestedAtUtc = null)
    {
        var manifest = Deserialize(json);
        if (manifest is null)
            return null;
        manifest.FullScanRequestedAtUtc = requestedAtUtc ?? DateTime.UtcNow;
        return manifest.Serialize();
    }

    /// <summary>
    /// A plain path array without a push index or upload times (the format older versions read),
    /// else an object with them.
    /// </summary>
    public string Serialize()
    {
        if (_files.Count == 0 && _uploadTimes.Count == 0 && Target is null)
            return JsonSerializer.Serialize(Paths);

        return JsonSerializer.Serialize(new Document
        {
            Target = Target,
            FullScanAtUtc = FullScanAtUtc,
            FullScanRequestedAtUtc = FullScanRequestedAtUtc,
            Paths = Paths.Where(path => !_files.ContainsKey(path)).ToList(),
            Files = _files.ToDictionary(file => file.Key, file => new[] { file.Value.Size, file.Value.ModifiedTicks }),
            UploadTimes = _uploadTimes.Count == 0
                ? null
                : _uploadTimes.ToDictionary(file => file.Key,
                    file => new[] { file.Value.Size, file.Value.LocalTicks, file.Value.RemoteTicks })
        });
    }

    /// <summary>
    /// Rebuilds a manifest from its persisted JSON. A null, blank, or malformed
    /// value yields <c>null</c> so callers treat it as "no baseline yet" rather
    /// than an empty tree (which would look like everything was deleted).
    /// </summary>
    public static SyncManifest? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            if (json.TrimStart().StartsWith('['))
            {
                var paths = JsonSerializer.Deserialize<List<string>>(json);
                return paths is null ? null : new SyncManifest(paths);
            }

            var document = JsonSerializer.Deserialize<Document>(json);
            if (document is null)
                return null;
            var manifest = new SyncManifest(document.Paths ?? [])
            {
                Target = document.Target,
                FullScanAtUtc = document.FullScanAtUtc,
                FullScanRequestedAtUtc = document.FullScanRequestedAtUtc
            };
            foreach (var (path, stats) in document.Files ?? [])
            {
                if (stats is [var size, var ticks])
                    manifest.RecordFile(path, size, new DateTime(ticks, DateTimeKind.Utc));
            }
            foreach (var (path, stats) in document.UploadTimes ?? [])
            {
                if (stats is [var size, var local, var remote])
                    manifest.RecordUploadTime(path, size,
                        new DateTime(local, DateTimeKind.Utc), new DateTime(remote, DateTimeKind.Utc));
            }
            return manifest;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private sealed class Document
    {
        [JsonPropertyName("target")] public string? Target { get; init; }
        [JsonPropertyName("fullScanAtUtc")] public DateTime? FullScanAtUtc { get; init; }

        // Header fields stay ahead of the paths: ReadPushHeader reads only the start of the JSON.
        [JsonPropertyName("fullScanRequestedAtUtc")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTime? FullScanRequestedAtUtc { get; init; }
        [JsonPropertyName("paths")] public List<string>? Paths { get; init; }
        [JsonPropertyName("files")] public Dictionary<string, long[]>? Files { get; init; }

        [JsonPropertyName("uploadTimes")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, long[]>? UploadTimes { get; init; }
    }
}
