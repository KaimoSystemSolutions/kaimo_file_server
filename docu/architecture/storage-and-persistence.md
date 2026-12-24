# Storage and Persistence

This document describes where Kaimo File Server keeps its state: the PostgreSQL database, the
storage pools on disk, version blobs, recycle bins, the snapshot cache and the change log, and how
these stores relate to each other.

Related: [System overview](system-overview.md) · [Domain model](domain-model.md) ·
[Background services](background-services.md) ·
[SMB lifecycle events and snapshots](../external-access/smb/lifecycle-events-and-snapshots.md)

## State at a glance

A single logical file is represented in up to five independently durable stores:

| Store | Location | Content | Authority |
|---|---|---|---|
| File system | `<pool>/<share>/…` | Live file content and the share's `.RECYCLE_BIN` | Authoritative for content |
| PostgreSQL | `kaimo_file_server` database | Metadata, ownership, ACLs, version rows, shares, configuration | Authoritative for permissions and history |
| Version blobs | `<pool>/.kaimo-versions/` | Compressed, content-addressed historical content | Referenced by `file_versions` rows |
| Elasticsearch | index `kaimo-files-v3` | Searchable file names and content (engine "Elasticsearch") | Derived, rebuildable |
| PostgreSQL | tables `search_documents`, `search_terms` | Searchable file names and content (engine "local indexing") | Derived, rebuildable |
| Snapshot cache | `/data/kaimo-system/.kaimo-snapshots/` | Materialized @GMT "Previous Versions" views for SMB | Derived, rebuildable |

No transaction spans these stores. `FileService` (`src/Kaimo_File_Server.Core/Services/File/FileService.cs`)
performs the file-system operation first and then applies database side effects (ownership, ACL path
updates, version rows, change-log entries) from central helper methods. Derived stores are fed
asynchronously from the change log.

## PostgreSQL

PostgreSQL 17 (Npgsql provider) is the only database. All .NET processes use one EF Core context,
`ApplicationDbContext` (`src/Kaimo_File_Server.Infrastructure/Persistence/ApplicationDbContext.cs`),
obtained through `IDbContextFactory<ApplicationDbContext>`. Migrations live in
`src/Kaimo_File_Server.Infrastructure/Migrations/` and are applied only by the Host. Release 1.0
starts from a single baseline migration (`InitialCreate`); pre-1.0 beta databases cannot be
upgraded, and the Host refuses any database whose migration history it does not know.

Tables by area:

| Area | Tables |
|---|---|
| Identity and organization | `users`, `groups`, `user_groups`, `roles`, `departments`, `department_users`, `scoped_role_assignments` |
| Shares and files | `share_definitions`, `file_metadata`, `access_entries`, `file_versions`, `recycle_bin_entries` |
| Authentication and security monitoring | `revoked_web_tokens`, `login_attempts`, `client_activity`, `refresh_tokens` |
| Client sync API | `sync_devices`, `device_sync_profiles`, `client_request_receipts`, `file_change_log` |
| External storage | `provider_profiles`, `storage_connections`, `storage_authorization_transactions`, `storage_device_authorization_sessions`, `storage_connection_credential_leases`, `sync_definitions`, `sync_definition_runtimes`, `cloud_access_shares`, `cloud_access_grants` |
| Sharing | `share_links` |
| SMB integration | `samba_lifecycle_event_receipts` |
| Notifications | `notification_events`, `mail_rules`, `mail_templates`, `mail_deliveries` |
| Audit log | `audit_entries` |
| Configuration | `config_settings` |

`config_settings` is a key/value store shared by all processes. It holds desired state (for example
`services.smb.enabled`, `services.webdav.enabled`), runtime settings and the search indexer cursor.

## Storage pools and shares

- Every directory directly under `Storage:RootPath` (default `/data/storage`) is a **pool**. Each pool
  is a separate bind mount (`/data/storage/pool01`, `/data/storage/pool02`, …).
- A **share** (`ShareDefinition`) is a directory inside a pool. `ShareDefinition.Path` is its absolute
  path; all share I/O resolves through it (`src/Kaimo_File_Server.Infrastructure/Services/Files/FileServiceFactory.cs`).
- A share can be moved to another pool (share management, and Home folders → Settings for the
  `users` share). `SharePoolMoveService` (`src/Kaimo_File_Server.Infrastructure/Services/Pools/SharePoolMoveService.cs`)
  disables the share for the duration of the move (SMB drops it within one share sync and closes its
  sessions; every other transport refuses a disabled share), renames the folder or, across file
  systems, copies it into a space-reserved staging folder that is published atomically, updates
  `ShareDefinition.Path`, removes the source and restores the previous enabled state. ACLs, metadata,
  links and versions are share-relative; version blobs follow via `VersionStorageReconcilerService`.
- A pool can carry a display label, stored in `config_settings` under `storage.poolNames`
  (`src/Kaimo_File_Server.Core/Storage/StoragePoolNaming.cs`). The label is presentation only; I/O
  always uses the mount path.

### Path model

- Inside a share every path is **share-relative**, uses forward slashes and is normalized through
  `ShareRelativePath`. The share root is the empty string `""`.
- `FileSystemStorage.ToAbsolutePath` (`src/Kaimo_File_Server.Infrastructure/Storage/FileSystemStorage.cs`)
  maps a share-relative path to an absolute one through `ShareRelativePath.ToContainedAbsolutePath`,
  which rejects any path that escapes the share root, including sibling-prefix escapes
  (`/data/share` vs. `/data/share2`).
- Moves can land on a different path than requested (a timestamp suffix is appended on a name
  collision in the recycle bin). `IStorageEngine.MoveAsync` returns the actual destination, and all
  metadata and ACL updates use that returned path.

### Reserved namespaces

`ShareEntryPolicy` (`src/Kaimo_File_Server.Core/Helpers/ShareEntryPolicy.cs`) classifies the first path
segment of every share:

| Namespace | Purpose |
|---|---|
| `.RECYCLE_BIN` | Per-share recycle bin |
| `.kaimo-*` | Server-internal data (for example `.kaimo-close-captures` for SMB close captures). Hidden from every client protocol and rejected as a client write target |

## Recycle bin

When `ShareDefinition.IsRecycleEnabled` is set, deleting an item moves it to
`.RECYCLE_BIN/<original path>` instead of removing it. The move is a rename from the perspective of
ACLs, versions and the change log (`FileChangeType.Renamed`). Deleting inside `.RECYCLE_BIN` removes
the item permanently. SMB deletes follow the same rule inside the VFS module
(`src/samba-vfs/module/recycle_move.h`).

### Limits

Each recycle root (the share's `.RECYCLE_BIN`, or every `<userId>/.RECYCLE_BIN` of the home-folder
share) can be limited:

- **Maximum size**: `ShareDefinition.RecycleMaxSizeMode` is `Inherit` (global default
  `recycle.maxSizeBytes` in `config_settings`, 0 = unlimited), `Custom` (`RecycleMaxSizeBytes`) or
  `Unlimited`. Above the limit, the oldest deleted items are purged first until the bin is at or
  below it. Deleting never fails because of the limit.
- **Retention**: `RecycleRetentionDays`; items deleted longer ago are purged. Empty = never.

`RecycleBinJanitorService` (Web host, hourly) enforces both on disk for every enabled share with an
enabled bin, so deletes over Web, REST, WebDAV and SMB are treated alike; a bin may exceed its limit
until the next run. The deletion time is the first run that saw an item (`recycle_bin_entries`), not a
file timestamp: a folder moved into the bin keeps its children's old times, and bin folders change
on every delete. A changed inode change time (restore and delete again) restarts the clock, so an
item is purged at most one run late and never early. Purging an item removes it from disk, deletes
its metadata/ACL rows and versions and appends a `Deleted` change-log entry. Folders are removed
once a purge emptied them, or when they are empty and older than the retention themselves; the bin
root always stays. Links are never followed and other mounted file systems are skipped.

## File versions

Implemented by `FileVersionService` (`src/Kaimo_File_Server.Core/Services/Versioning/FileVersionService.cs`):

- **Location.** `PoolVersionStorageLocator` places blobs in `<pool>/.kaimo-versions`, in the same pool
  as the share and outside every share folder. A share that is itself a pool root has no version
  storage.
- **Layout.** Blobs are content-addressed by the SHA-256 of the uncompressed content and stored
  gzip-compressed as `AB/CD/<sha256>.bin.gz`.
- **Deduplication.** If the newest version already has the same hash, no version is created; if a blob
  with that hash exists, it is reused.
- **Isolation.** Each `file_versions` row carries its `ShareId`, so histories of files with the same
  relative path in different shares never mix.
- **Policy.** One global `VersioningPolicy` (config key `versioning.policy`, Settings → Versioning)
  applies to every share. `VersioningPolicyStore` holds it per process and re-reads it every 30 s, so
  Web, SMB bridge and Host converge without a restart.
- **What is versioned.** `CaptureVersionAsync` checks, before hashing: the global switch, the exclusion
  patterns (globs, case-insensitive; without `/` matched against the file name, with `/` against the
  share-relative path; `**/` matches zero or more folders, so `**/node_modules/**` also hits the share root; defaults cover Office/LibreOffice lock files, editor swap files, `Thumbs.db`,
  `.DS_Store`, `desktop.ini`, plus write-once bulk data: video, photos, audio, PDF, disk images, archives, executables and
  installers, which would otherwise be stored twice) and the size limit (default 256 MB, 0 = unlimited). Files pulled in by an
  external-storage sync do not create versions. Temporary names (`*.tmp`, `*.part`, …) are
  deliberately not excluded: safe-save editors and browsers write the new content under such a name and
  rename it into place, and the history moves with the rename.
- **Renames and safe-save.** History follows a rename. When the destination already has history (a
  replace-style rename), `VersionHistoryMerge` merges both instead of discarding the destination's:
  versions are renumbered by time, a destination row in the same second as a moved row is displaced,
  and if the replaced file had newer rows, a copy of the moved content's newest row (sharing its blob)
  becomes the newest version, so retention keeps protecting the live content. This keeps the history of
  editors that rename a temporary file over the document (LibreOffice and others). Word and Excel instead
  move the document aside first (`report.docx → ~WRL0001.tmp`, then `~WRD0000.tmp → report.docx`, then
  delete the moved-aside file): `RecentVersionRenames` remembers for 30 s where a file's history went,
  and a rename onto that name brings the history back before the new content lands on top. It applies
  to files only and lives per process (a save sequence arrives through one transport).
- **Retention.** `VersionRetentionPlanner` keeps every version of the last 24 h, then one per hour up to
  2 days, one per day up to 30 days and one per week after that; hard limits are 100 versions and
  90 days per file (all configurable). With these defaults a file saved hourly keeps about 85 versions,
  so the cap never cuts the daily and weekly tiers. The newest version of an existing file is never removed by any
  rule, because snapshots are taken after a write and it is the only copy of the current content.
- **Space guard.** A version is skipped (never the file operation itself) when writing the blob would
  leave no more than the `DiskSpaceGuard` reserve (5 %, at least 2 GiB, at most 50 GiB) free in the
  pool, the same check user writes pass. A restore whose current content cannot be kept as a version
  is refused (`VersionBackupUnavailableException`) unless that content already is the newest
  intact version (`IsNewestVersionAsync`) or the user confirms it a second time. After the write the
  restored content is snapshotted again (a new newest row sharing the existing blob), so retention never
  thins away the version that is now live.
- **Retention sweep.** `VersionStorageReconcilerService` (Host only) runs every 6 h. It first runs
  `VersionRetentionSweeper`: removes legacy rows without a share and rows of deleted shares, applies the
  policy to unchanged files page by page (one query per page of paths, deletes in bounded batches),
  removes histories of files that no longer exist (7 days after a sweep first finds the file missing,
  recorded in `file_version_missing_paths` so the grace period survives restarts; never while the share
  root is missing or empty), and enforces the pool budget (default 10 % of the
  pool capacity) by pruning the oldest non-newest versions. Only blobs referenced solely by older
  versions count against the budget; the newest version of each file mirrors live content and
  unreferenced leftovers are reconciliation's job. Restic restores with "Overwrite" restore beside the
  live file only when that file's content cannot be versioned (excluded, too large, low space); shares
  without versioning (outside every pool, versioning off) are overwritten as chosen. It then moves blobs from the legacy location
  `<appdata>/.versions` into their pools and follows shares that moved to another pool.
- **Blob collection across processes.** Before deleting a blob, the collector moves it aside and checks
  the references again; a version committed by another process in the meantime gets its blob back. If
  that check fails, the parked blob is put back; reconciliation restores parked blobs (`*.gc.tmp`)
  whose original is missing, e.g. after a crash, instead of deleting them as stale temp files.

## Snapshot cache

The SMB bridge materializes "Previous Versions" (@GMT tokens) into
`/data/kaimo-system/.kaimo-snapshots/<share>/`, outside every share. The cache is rebuildable, bounded
per share and evicted by TTL (`Snapshots__Cache__*` settings). Details:
[SMB lifecycle events and snapshots](../external-access/smb/lifecycle-events-and-snapshots.md).

## Change log

`file_change_log` (`FileChangeLogEntry`, `src/Kaimo_File_Server.Core/Domain/ClientSync/FileChangeLogEntry.cs`)
is an append-only feed with one row per mutation:

- `Seq` is a globally monotonic identity, used as an opaque cursor. Web, bridge and Host append
  concurrently; `FileChangeLogRepository.AppendAsync` takes a transaction-scoped advisory lock
  around the insert, so commit order equals `Seq` order. A reader that has passed `Seq` N can
  therefore never miss a lower `Seq` that commits later.
- When a COMMIT succeeds but its acknowledgement is lost, the retry strategy appends the entry a
  second time under a new `Seq`. This is accepted: create, modify and delete entries are path-based
  and re-apply harmlessly; only a duplicated rename that lands after a later opposite rename can
  leave a stale search hit until the next reindex.
- Each row records `ShareId`, `Path`, `OldPath` (renames), `ChangeType`
  (`Created`, `Modified`, `Deleted`, `Renamed`, `SubtreeChanged`), `IsDirectory` and, when cheaply
  available, size and modification time.
- All transports write it through the `IFileService` mutation paths (`ScopedFileChangeLog`), including
  SMB events relayed by the bridge.
- Writes are best-effort and outside the file operation's transaction. Consumers tolerate a lost row:
  clients reconcile with a full delta, the search index can be rebuilt.

Consumers:

| Consumer | Process | Use |
|---|---|---|
| `SearchIndexingService` | Web | Tails the log from a persisted per-engine cursor and writes the selected search index |
| `SyncApiController` | Web | `GET /api/v1/sync/{shareId}/changes?since=N` and the long-poll wait endpoint |
| `ClientSyncRetentionService` | Web | Prunes rows older than the retention window |

## Audit log

`audit_entries` (`AuditEntry`, `src/Kaimo_File_Server.Core/Domain/Auditing/AuditEntities.cs`) records who
did what to which object: time, actor, channel, action, target, values before and after, and the run ID
of a sync or backup run if one caused it.

- Names of actor and target are stored as they were at the time of the event and there are no foreign
  keys, so an entry stays readable after its user or object is deleted.
- `AuditAction` and `AuditTargetType` are stored as numbers: values are only appended, never renumbered.
  Each needs a `Web_Audit_Action_*` or `Web_Audit_Target_*` text in both language files.
- `IAuditLog.Record` only puts the entry into a bounded in-memory queue (10,000 entries); it neither
  waits nor throws. The writer of each process stores the queue in batches of up to 500. Entries are lost
  if the process is killed before they are stored or if the queue overflows during a database outage; the
  overflow is reported in the system log (event 2702).
- If a COMMIT succeeds but its acknowledgement is lost, the retry stores the batch a second time.
- The only index is on time and ID. Actor and target are matched by a part of their name, which reads the
  selected period (about 0.3 s for one million entries).
- Entries are never updated. They are deleted only by `AuditRetentionService` when they are older than the
  configured number of days.

### Administrative changes

`AdminAuditInterceptor` (`src/Kaimo_File_Server.Infrastructure/Auditing/`), a `SaveChanges` interceptor on
every context of the factory, records changes of permissions, accounts and configuration. Its entries are
inserted by the same `SaveChanges` as the change itself, so neither is stored without the other; the queue
described above is not involved.

| Recorded | Events |
|---|---|
| Users, groups, roles, departments, shares, virtual shares, share links, devices, storage connections, syncs, backup repositories and jobs, mail rules and templates, global search exclusions | Created, changed, deleted |
| Permissions on files, folders and virtual shares; departments of a backup repository | Granted, changed, revoked |
| Role assignments, members of groups and departments | Added, removed |
| Accounts | Password changed, second factor enabled or removed, recovery codes renewed, SMB lock lifted |
| Settings (`config_settings`) | Changed, if a user made the change |

- **Coverage:** `AuditedEntities` lists the entities and assigns every column to *shown*, *masked* or
  *ignored*; a test fails when a mapped column is in none of them. Bulk statements (`ExecuteUpdate`,
  `ExecuteDelete`) bypass the interceptor, so audited data must be written through tracked entities.
- **Values:** before and after contain only the fields that differ, one `Name: value` per line, with the
  property names of the code. IDs are replaced by the names they have at that moment. Password hashes,
  credentials, JSON fields and text settings with a secret-like name, and logins in URLs appear as `***`.
  A setting saved for the first time is compared with its default (`ConfigSetting.Previous`), a stored JSON
  value with its current format, so that only what the user changed appears. List items with an `Id` are
  compared by it and shown by name (`Rules[Office].Enabled`), others by position.
- **Replaced lists:** callers that delete and re-insert all rows of a list only cause entries for the rows
  that differ afterwards.
- **Actor:** `AuditActor.Current` follows the asynchronous flow. `AuditActorMiddleware` sets it for HTTP
  requests, `AuditActorCircuitHandler` for UI events, `BackupRestoreExecutor` for a restore (with the run
  ID). The anonymous request that ends a OneDrive or Dropbox sign-in takes the user who started it from
  the authorization ticket. Without an actor the entry belongs to the server itself.
- **Cost:** a save without an audited entity, such as file metadata, only checks the types of the tracked
  entities. An administrative change costs a few milliseconds for reading the previous values and names.

Not recorded:

- Memberships, permissions and share links that disappear because their user, group or object is deleted;
  the deletion itself is recorded.
- Personal preferences (language, formats, photo, own search exclusions), devices removed by the retention
  and runtime state such as time stamps, cursors and renewed tokens.
- Settings the server writes without a user. A setting that was never stored has no value before.

### File operations

Every write to a local or virtual share leaves one entry per operation through `FileAudit`
(`src/Kaimo_File_Server.Core/Services/Auditing/`), which only calls `IAuditLog.Record`. Measured with 4 KB
files on PostgreSQL 17, writing took the same time with and without it (median 26 ms per file).

| Source | Recorded by |
|---|---|
| Web interface, REST API, WebDAV, uploads through share links, syncs over `IFileService` | `FileService` after the operation succeeded |
| SMB | `FileService.External` as the last step of a lifecycle event; `FileEventGrpcService` sets the user of the event as the actor |
| Virtual shares and virtual folders (remote storage) | `RemoteMountFileService` for REST and WebDAV, `RemoteCloudAccessFileBrowserViewModel` for the file browser, `CrossShareTransferService` for copies from another share |
| Recycle bin cleanup, deletion of a home folder, restore from a backup | `RecycleBinJanitor`, `HomeDirectoryService`, `BackupRestoreExecutor` |

- **Target:** `share/path` with the ID of the share; folders end with `/`. A rename, a move and the recycle
  bin store the new place as the value after. The operation on a folder is one entry, not one per file in it.
- **Only what changed:** creating a folder that exists and deleting an item that is already gone succeed
  without an entry. An operation that fails has none either, unless it already changed part of the content:
  a deleted folder, an extracted archive or a restore from a backup that stops half way is recorded as
  *Partly deleted*, *Archive partly extracted* or *Partly restored from backup* (`PartialChange` marks the
  exception where the content is changed).
- **Restore from a backup:** one entry per item that was put into the share, with its own path: a missing
  folder as a whole, in an existing folder each file. What was unchanged or skipped has none. A run that
  restored more than 1,000 items is one entry for the folder instead (`MaxAuditedItems`), because it
  could fill the queue. All entries carry the run ID.
- **Virtual shares:** the target is `virtual share/path` with the ID of the virtual share, also when it is
  mounted as a folder in a local share, so a file has one name however it was reached. Whether a file is
  new is taken from the listing of its folder that is already loaded, or from one listing per folder of an
  upload; if the provider cannot list the folder, the file counts as created.
- **Actor:** as for administrative changes. A sync acts as its user and carries the run ID; an anonymous
  upload is stored as `Link: <name>` without a user ID.
- **Grouping happens when the page is read** (`AuditLogStore.QueryGroupsAsync`), the table keeps single
  operations. `AuditOperations` recognizes the renames, temporary files and deletions with which programs
  save a document (within 30 s) and shows them as one *Changed*; a new file that is saved again or renamed
  in that time stays one *Created* with its last name. `AuditGrouping` then combines the same
  action of the same user, channel and top-level folder while the pauses are at most 5 minutes, and a sync
  run into one row per action. A page reads at most 5,000 entries, so a longer series continues on the next
  page. A filter on an action hides rows of this list and changes none of them: a save is a *Changed*,
  whatever its steps were. The export lists the single operations.

Limits:

- Reading and downloading are not recorded, nor are changes of time stamps only.
- Syncs that rsync writes directly to disk are not recorded; the history of a sync lists its files.
- Changes made at the provider of a virtual share, not through Kaimo, are not recorded, nor is what a sync
  pushes to external storage.
- Samba does not report whether a saved file is new. A file without ownership record counts as created, so
  a file that reached the share behind Kaimo's back does so on its first save.
- SMB entries carry the time at which the event was processed. An event that finally fails has no entry.

## Application data

`/data/kaimo-system` (`Storage:ApplicationDataPath`) contains process-wide secrets and caches:

| Path | Content |
|---|---|
| `.dp-keys/` | ASP.NET Data Protection key ring (application name `KaimoFiles`) |
| `.dp-certificate/` | Generated key-encryption certificate, unless `DataProtection:CertificatePath` points elsewhere |
| `.certs/` | Kestrel HTTPS certificate (Data Protection-encrypted), managed by `HttpsCertificateProvider` |
| `.external-storage/rsync-ssh/` | Client keys for rsync-over-SSH connections |
| `.kaimo-snapshots/` | Snapshot cache |
| `.kaimo-restic-cache/`, `.kaimo-restic-tmp/` | restic cache and owner-only temp files (SSH keys, CA files, GCS keys, rclone configs) of running restic processes |

The database, the Data Protection key ring and its key-encryption certificate form one unit: secrets
stored in the database (connection grants, SMTP password, share-link tokens) can only be decrypted
with the matching key ring. See [Security model](security-model.md).

## Backups

Database backups are `pg_dump` custom-format archives in `/data/kaimo-backups`, created by the Host.
File content is not part of the database backup. Procedure and configuration:
[Database backup and restore](../operations/database-backup-and-restore.md).

Encrypted file backups are written by the Web process into restic repositories (local, SFTP, SMB,
REST server, S3, cloud storage): one backup point per share or pool and run, each with an ACL manifest, plus — for the
content levels *Files + database* and *Full* — one system backup point with a fresh `pg_dump` and
the application data. Staging for manifests and the dump lives in `/data/kaimo-backups/restic-meta`
(owner-only, deleted after each run); system and pool restores go to
`/data/kaimo-backups/restic-restore`. Repositories, jobs, runs and a cache of the snapshot list are
stored in the `backup_*` tables. See [File backup and restore](../operations/file-backup-restic.md).
