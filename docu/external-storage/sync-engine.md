# Sync Engine

Server-side syncs mirror a folder of a local share with a folder behind a storage connection. They
run unattended in the Web process under the identity of a configured user, so every local write is
ACL-checked and recorded like any other file operation. Device ↔ server sync of the client apps is a
separate mechanism (see [Client Sync API](../external-access/sync-api.md)).

Related: [Connections and credentials](connections-and-credentials.md) · [Providers](providers.md) ·
[Background services](../architecture/background-services.md)

## Model

| Entity | Table | Content |
|---|---|---|
| `SyncDefinition` | `sync_definitions` | `ConnectionId`, `LocalShareId` + `LocalPath`, `RemotePath` (+ optional `RemoteProviderItemId`), `Mode`, `Schedule`, `AdvancedSettings`, `Enabled`, `RunAsUserId`, `MigrationSource` / `MigrationSourceChecksum` |
| `SyncDefinitionRuntime` | `sync_definition_runtimes` | Mutable run state: last run and last success, `CurrentJobId`, `LeaseOwner`, progress, sanitized `LastErrorCode`, per-item failures, `LastSyncManifest` |

Configuration and run state are separate so a running job never rewrites the configuration
aggregate. `(LocalShareId, LocalPath)` is unique. Both entities live in
`src/Kaimo_File_Server.Core/Domain/SyncDefinition.cs`.

**Modes** (`SyncMode`): `Pull` (remote → local), `Push` (local → remote), `TwoWay`.

**Advanced settings** (`CloudSyncAdvancedSettings`): maximum file size, excluded extensions,
upload and download bandwidth limits, `SyncDeletions` (two-way: propagate deletions; pull: full
local mirror), and for push `PushMirror`, `PushComparison` and `PushVerifyIntervalHours` (see
[Push: local index and mirror](#push-local-index-and-mirror)).

## Execution

```mermaid
flowchart LR
    sched[CloudSyncSchedulerService] -- due definitions --> runner[CloudSyncJobRunner]
    manual[Manual run] --> runner
    runner --> exec[CloudSyncExecutionService]
    exec -- decrypt grant, open session --> prov[Provider]
    exec -- RunAsUserId context --> fs[IFileService]
    exec -- runtime, manifest --> db[(sync_definition_runtimes)]
```

1. **Scheduling.** `CloudSyncSchedulerService` evaluates enabled definitions. A schedule selects hours
   of the day (`ActiveSlots`, in the server time zone; an hour skipped by the spring-forward gap runs in the
   following hour) and an evaluation interval (1 s – 24 h, default 60 s).
   A successful run becomes eligible again after its interval has elapsed. Saving a definition wakes
   the scheduler immediately.
2. **Queueing.** Scheduled and manual runs go through the same `CloudSyncJobRunner`, which executes
   them off the request thread and reports progress.
3. **Coordination.** `DatabaseCloudSyncOperationCoordinator` keeps a per-share operation lease in
   `config_settings`, visible to Web and SmbBridge alike, so path edits, deletes and concurrent runs
   on the same share exclude each other. A run that finds the share busy is dropped (`Busy`); it
   never interrupts the running one. The lease is renewed every minute (lifetime 5 minutes) and has
   an absolute lifetime of 6 hours: a few minutes before that, while the lease is still valid, the
   running sync is stopped and ends as `Interrupted`. Such a run is neither recorded as failed nor
   notified; its last successful run stays unchanged, so the scheduler starts it again and the new run
   continues from the state already transferred. A sync whose heartbeat failed for longer than the
   lease lifetime (e.g. its process lost the database) may be taken over after expiry; it then stops
   the same way instead of overlapping with the new owner.
4. **Execution.** `CloudSyncExecutionService` (`src/Kaimo_File_Server.Infrastructure/ExternalStorage/CloudSync/`) loads
   the definition, decrypts the connection grant, opens a provider session and runs the transfer as
   `RunAsUserId`. Browse-capable providers go through the generic engine
   (`ICloudConnection.SyncAsync`, with `RemoteFileStoreSyncAdapter` for protocol providers); rsync
   uses `IOptimizedStorageSync`.
5. **Completion.** Success updates only the runtime row. A run that finished but skipped individual
   items is recorded as completed with the item failures listed. Failures store an allow-listed
   provider code or the generic `sync_failed`; exception text is never persisted. Rotated provider
   grants are written to the connection before they are acknowledged.

Files written locally by a sync do not create file versions.

## Two-way reconciliation and deletions

Two-way sync compares both sides. An item present on only one side is ambiguous: newly created
there, or deleted on the other side. The engine resolves this with a **manifest** of share-relative
paths that existed after the last converged run (`SyncDefinitionRuntime.LastSyncManifest`).

- A manifest is built after every successful **TwoWay** and **Pull** run (pull uses it to tell
  remote-backed items from local-only ones).
- When `SyncDeletions` is enabled on a two-way sync, the previous manifest is consulted:

  | One-sided item in previous manifest? | Interpretation | Action |
  |---|---|---|
  | Yes | Deleted on the other side | Delete on this side too |
  | No | Newly created | Copy across |

- The manifest also holds the server times of uploaded files, see
  [Change detection](#change-detection-and-modification-times). They are used with and without
  `SyncDeletions`.
- Without a stored manifest every one-sided item counts as new, so a first run can only copy, never
  mass-delete.
- A deletion that fails (no delete permission, a file held open) keeps the path in the new
  manifest, so the next run retries it instead of copying the surviving item back.
- A local deletion applied by the sync honors the share's recycle bin
  (`ShareDefinition.IsRecycleEnabled`). Remote deletions use the provider's delete; a provider that
  cannot delete fails the run instead of resurrecting the item.
- `.RECYCLE_BIN` and `.kaimo-*` entries are excluded from reconciliation (`ShareEntryPolicy`).

## Push: local index and mirror

A push run records a **local index** in the manifest: the size and modification time of every
file it knows to be on the remote, plus the target (connection, remote folder, share, local folder)
the index describes.

- **Comparison** (`PushComparison`): with `Index` (default) a folder whose local entries all match
  the index is not listed remotely; only changed folders are. With `Full` every run lists the remote.
- **Full check** (`PushVerifyIntervalHours`, 1–720 h, default 24 h): the index is trusted only that
  long after the last run that listed the remote. The next run then lists everything again and
  catches changes made directly on the remote (missing files and older remote copies are uploaded
  again; a newer remote copy is kept, as in every push).
  An index built for another target is never used.
- The sync detail view shows the comparison, the last and the next full check. It reads only the
  manifest header (`SyncManifest.ReadPushHeader`: target, scan time, pending request, written
  before the paths), never the whole index. An index stored for another local/remote pair counts
  as never checked. **Run full check** (push only, in the "more" menu) stores the time of the
  request (`fullScanRequestedAtUtc`, `SyncManifest.RequestFullScan`) and queues a run; while a
  request is pending the index is not trusted, so that run lists the remote completely, and the
  last completed check stays visible. The run clears the request it started with. If a run is
  already going, it finishes as it started and keeps any newer request, and the full check is
  queued to follow right after it
  (`ICloudSyncJobRunner.EnqueueFollowUp`; not after a cancelled run). Both the request and the
  finishing run write the manifest with `ISyncDefinitionRepository.UpdateManifestAsync`, a
  compare-and-swap on the stored manifest, so neither overwrites the other with an older copy.
- **Mirror** (`PushMirror`, shown as "Synchronize deletions" for push): whatever exists only
  remotely in a listed folder is deleted there. With the index, a folder in which an indexed entry
  is gone locally is listed, so local deletions reach the remote on the next run; items that only
  ever existed remotely in an unchanged folder are removed at the next full check. Excluded files
  (size limit, extensions) and `.RECYCLE_BIN`/`.kaimo-*` entries are never deleted. Neither is an
  item that exists locally when deletions run (`IFileService.EntryExistsForSyncAsync`, which
  bypasses the ACL filter): an entry the sync user may no longer see, or one created after its
  folder was listed, keeps its remote copy.
  `SyncDeletions` has no effect on push: definitions switched over from two-way or pull may still
  carry it from a time it was hidden for push.
- Deletions run **after** every upload of the run, so a file moved locally reaches its new place
  before the old copy disappears. Each remote folder a deletion changed then gets the local
  folder's time again (the sync root excepted, as during the walk). A deletion that fails keeps its path in the manifest, so the
  next run lists that folder again and retries it.
- **Mass-deletion guard:** a run that would delete at least 20 files and more than half of the
  remote files deletes nothing and records a failure instead. Files inside a remote folder to be
  deleted are counted; the remote file count is the larger of what the previous run left on the
  remote (`CloudSyncTransferOptions.PushMirrorKnownFiles`) and what this run saw. This catches an
  empty local share (missing mount) and a wrong remote folder. The skipped deletions stay in the
  manifest and are checked again on every run.

## Change detection and modification times

A file present on both sides is compared by modification time; the newer copy wins (Pull/Push
only ever transfer in their own direction).

- **Tolerance 2 s.** Times within 2 s count as equal, because Dropbox, SFTP v3 and WebDAV
  `getlastmodified` keep whole seconds (FAT two). Inside that window a **size mismatch** still
  counts as a change and the raw time order picks the direction. Accepted limit: an edit on both
  sides within 2 s that keeps the size is not detected until the next edit.
- **Pull** stamps the remote mtime on the local file. **Push** hands the local mtime to the
  provider: OneDrive, Google Drive and Dropbox (`client_modified`) store it; SFTP sets it after
  the upload; SMB uses smbclient's `utimes`; WebDAV sends it twice, both
  best-effort: as `X-OC-Mtime` header with the upload (ownCloud convention, honored by rclone and
  Nextcloud) and as `PROPPATCH Win32LastModifiedTime` after it (honored by IIS and Kaimo).
- **Servers that keep the upload time** although they were sent the source time. After an upload, a two-way or push run asks the server for the
  file's size and time (`ICloudConnection.TryGetFileAsync`, implemented for WebDAV). If the server
  did not keep the local time, the manifest records size, local time and server time
  (`SyncManifest.UploadTimes`). As long as the remote file still has exactly this size and server
  time, it counts as old as the uploaded content: a two-way run does not download it again, and a
  local edit saved while the upload was running is pushed instead of being overwritten (two-way) or
  skipped (push). The same holds for a file saved while it waited for its upload: the record holds the
  size that was sent and the older time it was listed with, so the next run uploads it once more. A
  push keeps the records when it skips a folder by its index and reads them even
  when the index is not trusted. A pull uploads nothing itself but honors and keeps the records, so
  changing the mode to pull does not download earlier uploads. Any other size or time is a
  remote change and is compared as usual. Once a server is seen to keep the time of a file older than
  10 minutes, the rest of the run does not ask again; a younger file proves nothing, because the
  upload time is about the same as its own. A cancelled or failed run stores the records it got to
  (`SyncManifest.KeepUploadTimes`) but changes neither the paths nor the push index, so it is never a
  baseline for deletions; a killed process stores nothing. Files uploaded by another sync or program
  have no record. Without an answer (request failed) the next run compares the times as listed
  and downloads the file once more.
- **Dropbox lists `client_modified`** (the mtime the uploader set) instead of `server_modified`.
  Release note: files that came from the Dropbox desktop client and were pulled before this change
  still carry the newer `server_modified` locally, so a TwoWay/Push run re-uploads them once (no
  data loss; creates a new Dropbox revision). `client_modified` comes from the uploading client's
  clock.
- Creation times are not synchronized.

## Access times and folder times

- **Access time.** A pulled file gets `atime = mtime` of the remote copy (providers expose no
  access time, and the copy has not been opened since). Reading the local source for a push, and
  all server-internal reads (search indexing, version snapshots), restore the file's previous
  access time afterwards (`IStorageEngine.ReadAsync(path, preserveAccessTime: true)`), so the
  "last accessed" column only reflects real user access.
- **Folder times** are stamped post-order, like `rsync -t`: once a directory's content is
  processed, a directory whose direct children this run changed on **one side only** (including
  a directory the run created) gets the other side's directory mtime (and atime). A directory
  changed on both sides keeps its times; the sync root is never stamped. Locally this goes through
  `IFileService.SetModifiedAtAsync`; remotely through
  `ICloudConnection.TrySetDirectoryModifiedTimeAsync` (SFTP and WebDAV via the remote file store,
  a no-op elsewhere). Providers that list folders without a date (Dropbox) are skipped. Folder
  stamping is best-effort and never fails a run. Directory times are not compared for change
  detection.

## Legacy import

Older installations stored sync mappings and provider grants as JSON inside
`ShareDefinition.CloudSettings`. `LegacyCloudSyncMigrationHostedService` runs once at Web startup,
before scheduled work, and for each legacy mapping atomically creates a `StorageConnection` with an
encrypted grant, a `SyncDefinition` and its runtime. The unique `(LocalShareId, LocalPath)` index and
the source checksum make the import restart-safe and convergent. Editing an imported definition
clears its `MigrationSource`; deleting one leaves a disabled tombstone so it is not re-imported.
Successful runs of imported definitions also update the legacy timestamp and grant for compatibility.
