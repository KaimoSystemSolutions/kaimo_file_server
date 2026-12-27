# Downloads and Share Links

The Web host serves file bytes to browsers through plain HTTP endpoints rather than through the
Blazor Server circuit, and exposes public download and upload links for anonymous visitors. This
document describes the ticket mechanism behind both and the share-link model.

Related: [REST API v1](rest-api.md) · [Security model](../architecture/security-model.md) ·
[Mail notifications](../subsystems/mail-notifications.md)

## Ticket-based downloads

Browser downloads never stream through the SignalR circuit. The authenticated circuit (which knows
the signed-in user) issues a **single-use, short-lived ticket**; the browser then fetches the bytes
from a controller with `?ticket=…`. The controller resolves the ticket back to user and paths and
re-checks access through `IFileService` before streaming.

```mermaid
sequenceDiagram
    participant B as Browser
    participant C as Blazor circuit
    participant T as Ticket store (memory)
    participant D as Download controller
    participant F as IFileService
    B->>C: request download
    C->>T: Issue(user, share, paths) → ticket
    C-->>B: navigate to /api/…/download?ticket=…
    B->>D: GET with ticket
    D->>T: consume (single use, ≤ 5 min)
    D->>F: ACL re-check + ReadFileAsync
    D-->>B: stream (Content-Disposition: attachment)
```

| Endpoint | Ticket store | Content |
|---|---|---|
| `GET /api/files/download` | `FileDownloadTicketStore` | One file of a local share |
| `GET /api/files/download-zip` | `ZipDownloadTicketStore` | Several items streamed as a ZIP; access is re-checked per entry |
| `GET /api/public/download` | `PublicDownloadTicketStore` | Files of a public share link, streamed under the link creator's identity |
| `GET /api/cloud-access/download` | `CloudAccessDownloadTicketStore` | One file of a Cloud Access virtual share |
| `GET /api/database-backups/download` | `BackupDownloadTokenService` | A database backup archive (Data Protection-signed token, 2 min, single use) |
| `GET /api/system-logs/download` | `LogDownloadTokenService` | Log archive export of the scope and date range picked in the download dialog (Data Protection-signed token, 2 min, single use) |

The backup and log tokens are bound to the user who requested them. On download the controller
re-checks that this user still exists, is enabled and still holds `ManageBackups` or
`ViewSystemLogs` globally; a replayed, expired or tampered token gets `401`, a revoked permission
`403`. A disabled account gets `403` from the log download and `401` from the backup download.
Both endpoints answer `403` on a read-only demo.

The file, ZIP, public and Cloud Access tickets live in process-local `ConcurrentDictionary` stores
and expire after five minutes (`src/Kaimo_File_Server.Web/Services/*TicketStore.cs`).

## Share links

A `ShareLink` (`src/Kaimo_File_Server.Core/Domain/ShareLink.cs`, table `share_links`) grants
anonymous access to one subtree of a local share. `Kind` distinguishes **download** and **upload**
links; both share one entity, repository and policy code.

| Field | Download link | Upload link |
|---|---|---|
| Target (`ShareId`, `RootRelativePath`) | File or folder | Folder only |
| `PasswordHash` | Optional, BCrypt, throttled per link + address and per link ([Security model](../architecture/security-model.md)) | Same |
| Start/end window, enabled flag | Yes | Yes |
| `MaxAccessCount` / `AccessCount` | Downloads | Uploaded files |
| `MaxBytesPerSecond` | Download rate | Upload rate |
| `MaxFileSizeBytes`, `MaxTotalBytes`, `UploadedBytes`, `AllowedExtensions` | – | Per-file limit (empty = 4 GiB, or the global ceiling if lower), byte quota, allowed types |
| `RequireUploaderName` | – | One folder per entered name (see [One folder per name](#one-folder-per-name)); default off |
| `AllowOverwrite` | – | Visitors may replace existing files (see [Name conflicts](#name-conflicts)); default off |
| `BaseAddress` | Legacy, ignored (see [Link URL](#link-url)) | Same |

### Link URL

The public URL is `{base}/shared/{token}`. `ShareLinkService.BuildUrl` takes `{base}` from the
default address of the central domain list (`ServerDomainSettings`, config key `server.domains`,
Settings → Domains); without one it uses the address the browser currently uses
(`NavigationManager.BaseUri`). Link creators cannot choose an address. The same default address is
`{{ server.url }}` in notification mails. Until the domain list is first saved it is derived from
the legacy share-link addresses and the mail layout's public URL.

### Tokens

- A link URL contains a random, URL-safe token. The database stores its **SHA-256 hash** for lookup
  and a copy encrypted with the Web host's Data Protection keys so the URL can be displayed again
  (`ShareLinkTokenProtector`). Without the key ring the link keeps working but its URL cannot be
  reconstructed.
- The public landing page `/shared/{token}` validates window, enabled state, share, creator and
  password on the circuit; only then does it issue a download ticket, so nothing sensitive is sent
  in the browser's GET request.
- Accesses are consumed atomically (`IShareLinkRepository.TryConsumeAccessAsync`), so concurrent
  visitors can never exceed `MaxAccessCount`.
- Every request is executed as the **link creator**: if the creator is disabled, loses permission,
  or the share is disabled, the link stops working.

### Visitor cookie

All tabs of a browser are the same visitor of a link, for download and upload links alike. The
cookie `__Secure-kaimo_link` remembers, per link, a random visitor ID, the uploader's folder, the
files uploaded last and a password unlock (`src/Kaimo_File_Server.Web/Services/ShareLinks/PublicVisitor*.cs`).

- **Protection.** Same attributes as the web login cookie: `HttpOnly`, `Secure`, `SameSite=Strict`, no
  `Domain`. The content is encrypted and authenticated with Data Protection and bound to the link ID;
  an altered cookie, or one of another link, is ignored.
- **Scope.** The cookie path is the link's own endpoint `/auth/link/{linkId}`, so the browser sends it
  nowhere else. This is why the name carries `__Secure-` and not `__Host-`, which requires `Path=/`.
- **Handoff.** Like the login ([Web session](../architecture/security-model.md#web-session)): the circuit
  issues a single-use, 30-second ticket, the page posts it with a same-origin `fetch`, and
  `PublicVisitorController` reads the cookie, applies the change and writes it back. Neither the
  cookie's content nor the change reaches script.
- **Lifetime.** The visitor is remembered for 30 days after the last visit, a password unlock for
  24 hours. Changing the link password ends every unlock: an open page asks for the new password on
  its next action, while a transfer that is already running is completed. Window, quota, creator and
  share are still checked on every access.
- **Uploaded files.** The page of an upload link lists the files this browser uploaded last, also after
  a reload. The cookie keeps their names only, the newest up to 1000 bytes (about 40 files); nothing is
  read from the folder, so files of other visitors never appear.
- **Without a cookie** (blocked, plain HTTP) the link still works, but only the open page remembers the
  visitor.

"Link accessed" is notified once per visitor and link within 12 hours.

### Upload links

Upload links implement a drop box (`src/Kaimo_File_Server.Web/Services/ShareLinks/PublicUploadService.cs`):

1. The file name is stripped of any path, validated, and checked against `AllowedExtensions`.
2. The claimed size is checked against `MaxFileSizeBytes` and the global ceiling. An empty limit
   never follows a raised ceiling, so raising it does not widen existing links.
3. `TryReserveUploadAsync` reserves one file slot and the bytes in a single guarded
   `ExecuteUpdateAsync`, race-free across parallel visitors.
4. The browser posts the file to `POST /api/public/upload` (`PublicUploadController`) with a one-time
   ticket; the endpoint only hands the body to the reader on the circuit (`HttpUploadStream`), which
   did all the checks above. If the request does not arrive, for example because a proxy limits the
   body size, the file is read over the circuit (`InputFile`) instead, which is several times slower.
   Either way the upload streams with the claimed size as a hard cap and the
   link's rate limit applied. The progress shown is the higher of what the browser reports as sent and
   what the server has read, because a buffering proxy passes the file on only once it is complete.
   Once the browser has sent everything, the page shows how much the server has read ("Transferring"),
   then "Saving" until the file is stored.
5. The target name is the first free `name (n).ext`. An existing file is overwritten only when the link
   allows it and the visitor chose to, see [Name conflicts](#name-conflicts).
6. `IFileService.WriteFileAsync` writes under the creator's identity (ACL check, versioning, change
   log). The storage layer publishes only complete files.
7. On failure or cancellation, `ReleaseUploadAsync` returns the reservation.

#### Name conflicts

Before a selection is uploaded, `FindExistingAsync` looks for files of the same name in the target folder
(ignoring case). If there are any, the page asks once for all of them: do not upload, rename
(`name (2).ext`) or, only with `AllowOverwrite`, overwrite. Visitors should learn as little as possible about the folder:

- The question names no file and no count, and a renamed file is listed under its original name.
- After "do not upload", uploaded and skipped files are both listed as "Finished", and the selection is not
  added to the visitor cookie. What cannot be hidden is that a selection contains an existing name, and hints
  such as the progress shown or the number of files left.
- `AllowOverwrite` is checked again on the server for every file, so switching it off takes effect at once, also
  for pages that are already open.
- Overwriting uses the link creator's permissions and follows the share's versioning settings. It replaces an
  existing file at most once per selection, so selected files of the same name never replace each other.
- Without a question (new names, a folder the creator cannot list, a name taken after the check) files are
  renamed, never overwritten.

#### One folder per name

By default files go directly into the link's folder. With `RequireUploaderName` a visitor must enter a
name first, and their files go into `{link folder}/{name}`:

- `ClaimVisitorFolderAsync` turns the name into one valid folder name (at most 64 characters, no
  leading dots, invalid characters become `_`) and creates the folder if it is missing.
- The same name leads to the same folder, whatever its upper/lower case and whoever created it.
  Visitors sharing a folder do not see each other's files, but share its [name conflicts](#name-conflicts).
  Refused are only the name of an existing file and a folder the link creator cannot write to.
- One connection (an IPv4 address or an IPv6 /64 network) can create at most 100 folders per link and
  hour, all connections together at most 1000; using an existing one does not count.
- The name is kept in the [visitor cookie](#visitor-cookie) and cannot be changed by the visitor. A
  second tab uses the same folder. Someone who lost the cookie enters the same name again.
- The upload service refuses files without a claimed folder (`NameRequired`).

Touch devices also show a "Photos and videos" button. It is a second file input that accepts only
media (narrowed to `AllowedExtensions`, hidden if these contain no media type), because phones offer
their photo library only for such an input.

Visitors never see the folder's existing content. Each accepted upload is logged and can raise the
`sharelink.upload_received` notification.

### Settings and permissions

- Creating download links requires `ManageShareLinks`; upload links require the separate
  `ManageUploadLinks`. The creator must also hold the relevant file permission on the target
  (`CreateWriteData` for upload links).
- Upload links are globally switchable (`AllowUploadLinks`, default off) with a global per-file
  ceiling (`MaxUploadFileSizeBytes`, default 4 GiB, at most 30 GiB). A new link starts with 4 GiB. Switching them off stops existing
  upload links from accepting files.
