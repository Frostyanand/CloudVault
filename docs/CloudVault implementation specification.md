# CloudVault implementation specification

Dec 16, 2026 · @Instabroad

## 0. Rules for the agents building this

This document is the single source of truth. Every decision in it is final unless the owner changes it. Build exactly what it says, in the phase order of section 25.

1. **MUST** means required. **SHOULD** means required unless you hit a documented blocker. **MAY** means optional.
2. **Do not swap technologies.** No rclone in the product, no Dokany, no Cloud Files API, no Electron, no Windows Service, no ORMs (no Entity Framework). If you believe a decision is wrong, stop and write an `OPEN_QUESTION.md` entry with evidence. Do not work around it.
3. **Never destroy user data.** No code path may call Drive `files.delete` (permanent delete) or `emptyTrash` except the explicit “Delete permanently” GUI action. Every delete is a move to Drive Trash.
4. **Never evict or delete a local file that holds changes not yet uploaded.**
5. **Never log secrets.** Access tokens, refresh tokens, auth codes and client secrets never reach a log, exception message or crash dump.
6. **One phase at a time.** A phase is done only when every acceptance check in section 25 passes and its tests are green. Do not start phase N+1 on assumptions about phase N.
7. **Every Drive API call goes through the `DriveGateway` (section 9).** No other class creates HTTP requests to Google.
8. **Every remote-changing action goes through the operation queue (section 15).** The filesystem layer never calls Google directly to change anything.
9. **Write tests first** for the name mapper, safe-save detector, block cache map, change processor and queue state machine. These are pure logic and must have unit tests before integration.
10. When this document gives a number (timeouts, sizes, intervals), use it as the default and expose it in config (section 24). Do not invent other defaults.
11. Ask the owner before doing anything outside this document. Keep a `DECISIONS_LOG.md` of anything you had to decide that the spec did not cover.

## 1. Product summary and scope

CloudVault is a Windows 10/11 x64 tray app that mounts several Google Drive accounts as one drive letter (default `Z:`). Each account gets its own top-level folder. Folders open instantly from a local index, files stream on demand, and changes sync both ways.

**Owner’s setup:** 4 Google AI Pro accounts, each with 5 TB of Google storage (shared with that account’s Gmail and Photos). The app must not hard-code 4 accounts or 5 TB.

### In scope (v1)

- Tray icon with one-click **Pause / Resume sync**, status, and an **Open dashboard** item.
- Drive `Z:` showing `Z:\<Account label>\...` for each connected account’s **My Drive**.
- Instant folder listing from a persistent SQLite index, including right after a reboot.
- Streaming reads with range requests, a sparse block cache, and seeking.
- Copy, create, edit, rename, move and delete through Explorer, synced to Drive.
- Remote changes (web, phone, other apps) show up within about 60 seconds.
- Per-account dashboard: total, used, free, Drive vs Gmail/Photos, Trash, queue, transfer speed.
- “Keep offline” pinning for files and folders, from Explorer’s right-click menu and the GUI.
- Cache with a size limit and least-recently-used eviction.
- Starts at logon, survives crashes, reboots, network loss and expired logins.

### Out of scope (v1). Do not build.

- **Google Photos integration of any kind.** No Photos API, no Photos folder.
- Shared drives (Team Drives) and “Shared with me”. These MAY come in v2; the schema keeps a `space` column for them.
- Any merged or pooled folder that decides which account a file goes to. **This is forbidden, not just postponed** (section 2, ADR-01).
- Other providers (OneDrive, Dropbox). Keep the `IStorageProvider` interface so they can be added later, but implement only Google Drive.
- Encryption of file contents, sharing/permission editing, mobile apps, macOS/Linux.

### Non-negotiable behaviours

| Rule | What it means in code |
| --- | --- |
| Deletes are recoverable | Explorer delete → Drive `files.update {trashed:true}` |
| No silent overwrite | Remote changed since our base revision → keep both, as a conflict copy |
| No data loss on failure | Unsent local changes stay on disk until Drive confirms them |
| Accounts stay separate | Each file belongs to exactly one account; the user chooses which by choosing the folder |
| Real numbers only | Quotas come from `about.get` per account, refreshed every 10 minutes |
| GUI is optional | Closing the dashboard never stops the drive or sync |

## 2. Final architecture decisions

These decisions are closed. The reason is given so agents understand them, not so they can re-open them.

| ID | Decision | Rejected alternatives | Reason |
| --- | --- | --- | --- |
| ADR-01 | One top-level folder per account. No auto-placement across accounts. Combined total on dashboard is informational only. | Merged “pooled” folder | Drive API terms forbid tools that shard storage or get around Drive storage limits ([terms](https://developers.google.com/workspace/drive/api/terms)) |
| ADR-02 | Own engine in C# calling Drive API v3 directly | rclone mount, rclone + own index | rclone keeps folder metadata only in RAM, so nothing is instant after a reboot, and a second index would disagree with it |
| ADR-03 | WinFsp user-mode filesystem, mounted as a **network drive** | Dokany, Cloud Files API (cfapi), ProjFS | cfapi lives in a folder, not a drive letter, and apps’ default hydration downloads whole files; WinFsp is mature and supports network-drive mode |
| ADR-04 | SQLite (WAL mode) is the only metadata store | LiteDB, JSON files, in-memory | Crash-safe transactions, fast indexed lookups, one file to back up |
| ADR-05 | Per-user background process started by Task Scheduler at logon | Windows Service | A service runs in session 0, so its drive letter would not appear in the user’s Explorer |
| ADR-06 | Two processes: `CloudVault.Core.exe` (engine + mount) and `CloudVault.Tray.exe` (tray + GUI), over a named pipe | One process | GUI crash or close never affects the drive |
| ADR-07 | WPF on .NET 10 LTS with the built-in Fluent theme; tray via `H.NotifyIcon.Wpf` | WinUI 3, Electron, WinForms | Light, mature, single-file publish |
| ADR-08 | Remote change detection by polling `changes.list` every 45 s per account | Push notifications (`changes.watch`) | Push needs a public HTTPS endpoint with a valid certificate, which a desktop app does not have |
| ADR-09 | OAuth with the owner’s own Cloud project, client type **Desktop app**, publishing status **In production**, not verified, scope `drive` | Testing mode, `drive.file`, cookie reuse | Testing mode expires refresh tokens after 7 days; `drive.file` cannot see existing files; cookies are against policy |
| ADR-10 | Cache = sparse files, one per Drive file revision, with a 1 MiB block map in SQLite | Whole-file cache, rclone VFS | Streams huge files while storing only what was read |
| ADR-11 | Upload with Drive resumable uploads; session URI stored in SQLite | Simple/multipart upload | Survives reboots and network drops |
| ADR-12 | Cross-account move = download + upload + verify, then trash source | Server-side copy | Server-side copy across accounts is unreliable; MAY be added in a later phase as an optimisation |
| ADR-13 | Google Docs/Sheets/Slides appear as small read-only `.url` files that open in the browser | Auto-export to Office | Native docs have no binary content; export loses fidelity |
| ADR-14 | Use the Cloud project only on the **Standard Tier**; never link a billing account | Scaled Tier | Standard Tier usage never produces a charge ([pricing](https://developers.google.com/workspace/guides/quota-pricing)) |
| ADR-15 | Official `Google.Apis.Drive.v3` + `Google.Apis.Auth` NuGet packages for auth and metadata calls; raw `HttpClient` for media download ranges and resumable uploads | Hand-written REST everywhere | SDK handles auth and models; raw HTTP gives full control over streaming |

## 3. Prior art: what we reuse

No existing open-source project does what CloudVault needs, so we assemble it from proven parts. The hard kernel work is already done by WinFsp; we write only the user-mode logic.

| Project | What it is | Use in CloudVault |
| --- | --- | --- |
| [WinFsp](https://github.com/winfsp/winfsp) | Windows user-mode filesystem driver (GPLv3 + open-source exception, commercial licence available) | **Runtime dependency.** Install its MSI with ours. Start from its `memfs-dotnet` and `passthrough-dotnet` samples (in the repo under `tst/`) as the skeleton for `CloudVaultFileSystem` |
| [Google.Apis.Drive.v3](https://www.nuget.org/packages/Google.Apis.Drive.v3) | Google’s official .NET client | **Library dependency** for auth and metadata calls |
| [rclone](https://github.com/rclone/rclone) (MIT) | Mature Go cloud tool with a Drive backend and VFS cache | **Reference only, never shipped.** Read and port the logic of: `lib/encoder` (Windows-unsafe character mapping), `lib/pacer` (rate limiting and backoff), `backend/drive/drive.go` (Drive quirks, error codes, upload-limit detection), `vfs/vfscache` (sparse cache, ranges, write-back). Credit rclone in `THIRD_PARTY_NOTICES.md` for ported algorithms |
| [RcloneTray](https://github.com/iponkan/RcloneTray), Rclone UI, RClone Manager | Tray/GUI wrappers around `rclone mount` | Not used: they inherit rclone’s in-memory folder cache |
| [DokanCloudFS](https://github.com/viciousviper/DokanCloudFS) | Old C# cloud filesystem on Dokan | Not used; MAY be read for ideas on mapping Explorer calls to cloud calls |
| [GCSF](https://github.com/harababurel/gcsf) | Rust Google Drive FUSE filesystem | Not used: Linux/macOS only |
| [WinFsp.Native](https://www.nuget.org/packages/winfsp.native) | New MIT .NET binding with async I/O (v0.1.x) | Evaluated in Phase 0 only (section 25); default is the official `winfsp-msil` binding |

**Licensing note.** WinFsp’s open-source exception covers CloudVault if CloudVault is published under an open-source licence (MIT recommended). If the owner ever distributes it closed-source, a WinFsp commercial licence is required. For private personal use there is no issue.

## 4. Tech stack and repository layout

Everything is C# 14 on .NET 10 LTS, x64 only, nullable reference types on, warnings as errors.

### Packages (pin exact versions in `Directory.Packages.props`)

| Package | Used by | Purpose |
| --- | --- | --- |
| `winfsp.net` (WinFsp .NET layer) | Core.FileSystem | Filesystem callbacks |
| `Google.Apis.Drive.v3`, `Google.Apis.Auth` | Core.Google | OAuth and metadata API |
| `Microsoft.Data.Sqlite` + `SQLitePCLRaw.bundle_e_sqlite3` | Core.Data | Database |
| `Dapper` | Core.Data | Hand-written SQL to objects (allowed; it is not a full ORM) |
| `Microsoft.Extensions.Hosting` | Core | Generic host, DI, background services |
| `Serilog` + `Serilog.Sinks.File` | Core, Tray | Rolling logs |
| `StreamJsonRpc` | Core.Ipc, Tray | JSON-RPC over named pipe |
| `H.NotifyIcon.Wpf` | Tray | Tray icon and menu |
| `CommunityToolkit.Mvvm` | Tray | MVVM bindings |
| `xunit`, `NSubstitute` | Tests | Unit tests (do not use FluentAssertions v8+; its licence changed) |

No other packages without an entry in `DECISIONS_LOG.md`.

### Solution layout

```text
CloudVault.sln
 src/
  CloudVault.Core/              # exe: host, wiring, startup sequence
  CloudVault.Core.Domain/       # pure types + logic, no I/O (name mapper, safe-save detector, block map, state machines)
  CloudVault.Core.Data/         # SQLite schema, migrations, repositories
  CloudVault.Core.Google/       # DriveGateway, pacer, auth, upload/download clients
  CloudVault.Core.Index/        # initial crawl, change poller, change processor
  CloudVault.Core.Cache/        # block cache, eviction, pinning
  CloudVault.Core.Queue/        # operation queue + executors
  CloudVault.Core.FileSystem/   # WinFsp filesystem + handle table
  CloudVault.Core.Ipc/          # pipe server, contracts
  CloudVault.Contracts/         # DTOs shared by Core and Tray (no logic)
  CloudVault.Tray/              # exe: WPF tray + dashboard
  CloudVault.ShellExt/          # Explorer right-click menu (phase 6)
 installer/                     # WiX v5 project
 tests/
  CloudVault.Domain.Tests/
  CloudVault.Integration.Tests/  # needs a real test Google account, opt-in
  CloudVault.FsCompat.Tests/     # scripted Explorer/app scenarios against Z:
 docs/
  SPEC.md (this document), DECISIONS_LOG.md, OPEN_QUESTION.md, THIRD_PARTY_NOTICES.md
```

### Dependency direction

`Domain` depends on nothing. `Data`, `Google`, `Cache` depend on `Domain`. `Index` and `Queue` depend on `Data` + `Google` + `Domain`. `FileSystem` depends on `Data`, `Cache`, `Queue`, `Domain`; it MUST NOT reference `Google`. `Core` wires everything. `Tray` references only `Contracts`.

### Build output

- `dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true` for both exes.
- Install folder: `%LOCALAPPDATA%\Programs\CloudVault\` (per-user install, no admin except for the WinFsp MSI).
- Data folder: `%LOCALAPPDATA%\CloudVault\` containing `cloudvault.db`, `cache\`, `staging\`, `logs\`, `config.json`.

## 5. Google Cloud project and OAuth client setup

The owner does these steps once, by hand, before Phase 1. Agents MUST write them into `docs/SETUP_GOOGLE.md` and MUST NOT automate them.

1. Go to the Google Cloud console with any one of the owner’s Google accounts and create a project named `cloudvault-personal`.
2. **APIs & Services → Library:** enable **Google Drive API**. Enable nothing else.
3. **Google Auth Platform → Branding:** app name `CloudVault`, support email = owner’s address. No logo (a logo triggers brand verification).
4. **Audience:** user type **External**. Click **Publish app** so publishing status is **In production**. Do not leave it in Testing: test-user authorisations and their refresh tokens expire after 7 days ([Google](https://support.google.com/cloud/answer/15549945)).
5. **Data access:** add scope `https://www.googleapis.com/auth/drive`. Do not submit for verification. This is the personal-use case, which allows an unverified app with a user cap ([Google](https://developers.google.com/identity/protocols/oauth2/production-readiness/restricted-scope-verification)); 4 accounts is far below the 100-user cap.
6. **Clients → Create client:** type **Desktop app**, name `CloudVault Desktop`. Download the JSON.
7. **Billing:** do not link a billing account to this project. It stays on the free Standard Tier.
8. In CloudVault’s first-run screen, the owner clicks **Import OAuth client** and picks the downloaded JSON.

### What the owner will see when adding each account

A browser page “Google hasn’t verified this app”. Click **Advanced → Go to CloudVault (unsafe)**, then allow Drive access. This is expected for a personal unverified app. It appears once per account, not on every start.

### Rules for agents

- The client JSON is stored in `%LOCALAPPDATA%\CloudVault\oauth_client.json`, encrypted with DPAPI (section 22). Never commit it to git; add `oauth_client*.json` to `.gitignore`.
- Treat the client secret as non-confidential (Google’s own guidance for installed apps), but still never log it.
- Use **PKCE** (S256) and the **loopback redirect** `http://127.0.0.1:<random free port>/`. Do not use the removed out-of-band (`urn:ietf:wg:oauth:2.0:oob`) flow.
- Request `access_type=offline` and `prompt=consent` only when adding or re-authenticating an account, so Google returns a refresh token.
- Use `login_hint=<email>` when re-authenticating an existing account, so the right account is pre-selected.

## 6. Process model and components

Core owns the drive, the database, the tokens and all network traffic. Tray only displays state and sends commands.

*Diagram: Explorer is served from SQLite; only cache, queue and indexer talk to Google (CloudVault components · what calls what)*

Explorer’s calls never wait on Google for metadata; only reading uncached bytes and the background workers use the network, each account through its own gateway.

### Components inside Core

| Component | Responsibility | Owns |
| --- | --- | --- |
| `AccountManager` | Account lifecycle, tokens, per-account state machine | `accounts` table, token blobs |
| `DriveGateway` (one per account) | The only HTTP path to Google; pacing, retries, error mapping | Pacer, `HttpClient` |
| `Indexer` | First full crawl of an account | crawl state |
| `ChangePoller` + `ChangeProcessor` | Poll `changes.list`, apply changes to the index, invalidate cache | `page_token` |
| `Index` (repository) | Read/write `items`; path lookups | `items` table |
| `NameMapper` | Drive name ↔ Windows name, duplicate suffixes | pure logic |
| `BlockCache` | Sparse cache files, block maps, reads from Drive on miss | `cache\`, `cache_files`, `cache_blocks` |
| `CacheEvictor` | Keeps cache under limits, never touches pinned or dirty | runs every 5 min |
| `PinManager` | Pin rules, background download of pinned items | `pins` table |
| `StagingStore` | Local copies of files being written | `staging\`, `local_files` |
| `OperationQueue` + executors | Durable remote-changing work: upload, mkdir, rename, move, trash | `operations` table |
| `SafeSaveDetector` | Turns temp-file/rename save patterns into one content update | pure logic + 10 s window |
| `CloudVaultFileSystem` | WinFsp callbacks; reads index, cache and staging; enqueues ops | open handle table |
| `QuotaService` | `about.get` every 10 min and after big uploads | `accounts.quota_*` |
| `UploadBudget` | 750 GB/day per account accounting | `upload_ledger` |
| `IpcServer` | Named-pipe JSON-RPC for Tray | none |
| `SyncController` | Global and per-account pause/resume | `settings` |

### Startup sequence (Core)

1. Take a named mutex `Local\CloudVault.Core`. If already held, exit 0.
2. Load `config.json`; create folders if missing.
3. Open SQLite, run migrations, run `PRAGMA quick_check`. On failure: rename the db to `cloudvault.db.corrupt-<ts>`, restore the latest backup, or start empty and re-crawl (section 15).
4. Recover: reset ops in `RUNNING` to `PENDING`; check staging files against `local_files` (section 15).
5. Load accounts; decrypt tokens. No network yet.
6. **Mount `Z:` now**, serving from the existing index. The drive must be visible within 3 s of Core starting when the index exists.
7. Start the IPC server.
8. For each non-paused account, in parallel: refresh token → if never crawled, start `Indexer`, else start `ChangePoller` → start queue workers → start `PinManager`.
9. Start `QuotaService`, `CacheEvictor`, backup timer (every 6 h).

### Shutdown (logoff, Exit from tray, Windows shutdown)

1. Stop accepting new ops; let running uploads checkpoint (resumable session URI is already stored).
2. Unmount `Z:` (WinFsp `Stop`).
3. Flush and checkpoint SQLite (`PRAGMA wal_checkpoint(TRUNCATE)`).
4. Must finish within 10 s; anything still running resumes on next start.

### Threading

- WinFsp callbacks run on WinFsp’s thread pool. They MUST NOT block on the network for metadata: all metadata comes from SQLite. Only `Read` on an uncached block waits on the network.
- Use one SQLite write connection behind a single-writer `Channel` and a small pool of read connections. WAL mode allows readers during writes.
- Each account has its own `DriveGateway`, poller and queue workers, so one broken account never stalls another.

## 7. SQLite schema

One database file `cloudvault.db`. Open every connection with these pragmas: `journal_mode=WAL`, `synchronous=NORMAL`, `foreign_keys=ON`, `busy_timeout=5000`, `temp_store=MEMORY`, `cache_size=-65536`. Migrations are numbered SQL files in `CloudVault.Core.Data/Migrations/0001_init.sql`, tracked by `PRAGMA user_version`.

```sql
CREATE TABLE accounts (
  account_id        TEXT PRIMARY KEY,          -- GUID we generate, never the email
  email             TEXT NOT NULL UNIQUE,
  label             TEXT NOT NULL UNIQUE,      -- folder name under Z:\ (default = email local part)
  google_user_id    TEXT NOT NULL,             -- 'permissionId' from about.get, detects wrong-account re-auth
  root_file_id      TEXT,                      -- My Drive root id
  token_blob        BLOB,                      -- DPAPI-encrypted refresh token
  state             TEXT NOT NULL,             -- see section 8
  paused            INTEGER NOT NULL DEFAULT 0,
  page_token        TEXT,                      -- changes cursor
  crawl_state       TEXT NOT NULL DEFAULT 'NONE',  -- NONE|RUNNING|DONE
  crawl_next_page   TEXT,                      -- resume point for files.list
  quota_limit       INTEGER, quota_usage INTEGER, quota_drive INTEGER, quota_trash INTEGER,
  quota_updated_at  INTEGER,
  last_error        TEXT,
  created_at        INTEGER NOT NULL, updated_at INTEGER NOT NULL
);

CREATE TABLE items (
  item_id           INTEGER PRIMARY KEY,       -- local id, used as WinFsp IndexNumber
  account_id        TEXT NOT NULL REFERENCES accounts(account_id) ON DELETE CASCADE,
  drive_id          TEXT,                      -- Drive fileId; NULL until first upload completes
  parent_item_id    INTEGER REFERENCES items(item_id),
  drive_name        TEXT NOT NULL,             -- exact name on Drive
  win_name          TEXT NOT NULL,             -- mapped name shown in Explorer (section 11)
  win_name_key      TEXT NOT NULL,             -- upper-invariant win_name for case-insensitive lookups
  is_folder         INTEGER NOT NULL,
  kind              TEXT NOT NULL,             -- FILE|FOLDER|GOOGLE_DOC|SHORTCUT
  mime_type         TEXT,
  size              INTEGER NOT NULL DEFAULT 0,
  md5               TEXT,
  head_revision_id  TEXT,
  version           INTEGER,                   -- Drive 'version' field, increases on any change
  created_time      INTEGER, modified_time INTEGER,   -- UTC FILETIME ticks
  web_view_link     TEXT,
  shortcut_target   TEXT,
  trashed           INTEGER NOT NULL DEFAULT 0,
  local_state       TEXT NOT NULL DEFAULT 'SYNCED',  -- SYNCED|LOCAL_NEW|LOCAL_MODIFIED|LOCAL_DELETED|CONFLICT
  updated_at        INTEGER NOT NULL
);
CREATE UNIQUE INDEX ix_items_drive  ON items(account_id, drive_id) WHERE drive_id IS NOT NULL;
CREATE UNIQUE INDEX ix_items_child  ON items(parent_item_id, win_name_key) WHERE trashed = 0;
CREATE INDEX ix_items_parent        ON items(parent_item_id) WHERE trashed = 0;

CREATE TABLE cache_files (
  item_id          INTEGER PRIMARY KEY REFERENCES items(item_id) ON DELETE CASCADE,
  head_revision_id TEXT NOT NULL,              -- cache valid only for this revision
  path             TEXT NOT NULL,              -- cache\<account>\<drive_id>.<rev>.bin
  size             INTEGER NOT NULL,
  bytes_present    INTEGER NOT NULL DEFAULT 0,
  complete         INTEGER NOT NULL DEFAULT 0,
  verified         INTEGER NOT NULL DEFAULT 0, -- md5 checked after full download
  last_access      INTEGER NOT NULL,
  access_count     INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE cache_blocks (                    -- bitmap of present 1 MiB blocks
  item_id   INTEGER NOT NULL REFERENCES cache_files(item_id) ON DELETE CASCADE,
  chunk_no  INTEGER NOT NULL,                  -- each row covers 4096 blocks (4 GiB)
  bitmap    BLOB NOT NULL,                     -- 512 bytes
  PRIMARY KEY (item_id, chunk_no)
);
CREATE INDEX ix_cache_lru ON cache_files(last_access);

CREATE TABLE local_files (                     -- staging copies holding local writes
  item_id          INTEGER PRIMARY KEY REFERENCES items(item_id),
  path             TEXT NOT NULL,              -- staging\<guid>.bin
  base_revision_id TEXT,                       -- remote revision this edit started from; NULL for new files
  base_md5         TEXT,
  dirty            INTEGER NOT NULL,           -- 1 = must be uploaded
  open_handles     INTEGER NOT NULL DEFAULT 0,
  last_write       INTEGER NOT NULL
);

CREATE TABLE pins (
  pin_id      INTEGER PRIMARY KEY,
  item_id     INTEGER NOT NULL UNIQUE REFERENCES items(item_id) ON DELETE CASCADE,
  recursive   INTEGER NOT NULL,                -- folders: include future children
  created_at  INTEGER NOT NULL
);

CREATE TABLE operations (
  op_id         INTEGER PRIMARY KEY,
  account_id    TEXT NOT NULL REFERENCES accounts(account_id),
  kind          TEXT NOT NULL,   -- CREATE_FOLDER|UPLOAD_NEW|UPLOAD_UPDATE|RENAME|MOVE|TRASH|UNTRASH|XACCOUNT_COPY
  item_id       INTEGER NOT NULL,
  payload       TEXT NOT NULL,   -- JSON, schema per kind (section 15)
  depends_on    INTEGER REFERENCES operations(op_id),
  state         TEXT NOT NULL,   -- PENDING|RUNNING|WAIT_RETRY|WAIT_BUDGET|BLOCKED|DONE|FAILED|CANCELLED
  attempts      INTEGER NOT NULL DEFAULT 0,
  next_attempt  INTEGER,
  idempotency_key TEXT NOT NULL UNIQUE,  -- GUID, also written to Drive appProperties.cvop
  upload_session_uri TEXT, upload_offset INTEGER,
  bytes_total   INTEGER, bytes_done INTEGER,
  last_error    TEXT,
  created_at    INTEGER NOT NULL, updated_at INTEGER NOT NULL
);
CREATE INDEX ix_ops_ready ON operations(account_id, state, next_attempt);

CREATE TABLE conflicts (
  conflict_id   INTEGER PRIMARY KEY,
  item_id       INTEGER NOT NULL,
  conflict_item_id INTEGER,      -- the '(conflict ...)' copy
  reason        TEXT NOT NULL,   -- REMOTE_CHANGED|REMOTE_DELETED|NAME_TAKEN
  detected_at   INTEGER NOT NULL,
  resolved      INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE upload_ledger (     -- bytes uploaded per account, for the 750 GB/day rule
  account_id TEXT NOT NULL, ts INTEGER NOT NULL, bytes INTEGER NOT NULL
);
CREATE INDEX ix_ledger ON upload_ledger(account_id, ts);

CREATE TABLE history (           -- user-visible activity log, trimmed to 30 days
  id INTEGER PRIMARY KEY, account_id TEXT, ts INTEGER NOT NULL,
  kind TEXT NOT NULL, path TEXT, bytes INTEGER, result TEXT NOT NULL, message TEXT
);

CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
```

### Rules

- Every multi-row change (for example applying one page of changes) is one transaction.
- `item_id` values are never reused: declare the column `item_id INTEGER PRIMARY KEY AUTOINCREMENT` in the real migration. Purge rows trashed more than 30 days ago only at startup, before mounting.
- Each account’s root row: `kind=FOLDER`, `parent_item_id=NULL`, `win_name=label`, `drive_id=root_file_id`. The virtual drive root `\` is not a row; it lists account roots.
- Back up with `VACUUM INTO 'backup\cloudvault-<ts>.db'` every 6 h; keep the newest 3.

## 8. Accounts and authentication

Each account is an independent unit with its own tokens, poller, queue and state. A failure in one account never changes another account’s state.

### Account states

| State | Meaning | Drive folder on Z: | Network work |
| --- | --- | --- | --- |
| `ADDING` | OAuth in progress | hidden | none |
| `CRAWLING` | First index running | visible, filling as pages arrive | crawl only; uploads queued |
| `ACTIVE` | Normal | visible | poll + queue + pins |
| `OFFLINE` | No network or Google unreachable | visible, cached data readable | retry probe every 30 s, backing off to 5 min |
| `AUTH_REQUIRED` | Refresh token rejected (`invalid_grant`) or revoked | visible, read-only for uncached files (they fail with “device not ready”) | none until re-auth |
| `ERROR` | Unexpected repeated failure (10 in a row) | visible | probe every 5 min |
| `DISCONNECTING` | User removing account | hidden | finish or cancel queue |

`paused` is a separate flag, not a state. A paused account keeps its folder, serves cached data, and queues local changes, but does no network work except token refresh.

### Adding an account

1. Tray calls `Accounts.BeginAdd()`. Core starts a loopback listener on `127.0.0.1:<random port>` and opens the system browser at Google’s consent URL (scope `drive`, PKCE, `access_type=offline`, `prompt=consent select_account`).
2. On callback, exchange the code, then call `about.get?fields=user(emailAddress,permissionId,displayName),storageQuota`.
3. If `permissionId` already exists in `accounts`, reject with “This Google account is already connected”.
4. Encrypt the refresh token with DPAPI and store it. Create the account row (`state=CRAWLING`) and its root item (`files.get('root')`).
5. Default `label` = email local part (for example `alex.photos`). The user can rename the label at any time; renaming only changes `win_name` of the root row.
6. Start the Indexer.
7. The browser tab shows a plain page “CloudVault connected \<email>. You can close this tab.” Close the listener. Timeout: 5 minutes.

### Tokens

- Implement `IDataStore` from `Google.Apis.Auth` backed by `accounts.token_blob` (DPAPI, `DataProtectionScope.CurrentUser`, entropy = `account_id` bytes).
- Keep access tokens in memory only. Refresh 5 minutes before expiry, single-flight per account (one refresh at a time).
- On `invalid_grant`: set `AUTH_REQUIRED`, stop all workers for that account, show a tray notification “Sign in again to \<label>”. Never loop on refresh.
- Re-authentication uses `login_hint=<email>`. If the returned `permissionId` differs, reject (“You signed in with a different Google account”) and keep the old state.

### Disconnecting an account

The dialog MUST show counts before confirming: pending uploads, unsent bytes, pinned bytes, cached bytes. Options:

- **Wait for uploads, then disconnect** (default).
- **Disconnect now and discard unsent changes** (second confirmation required; lists file names).

Then: cancel pollers, revoke the token (`POST https://oauth2.googleapis.com/revoke`), delete cache and staging files for the account, delete its `items`, `operations`, `pins`, and the account row in one transaction. Files on Google Drive are never touched.

## 9. Drive API client layer (`DriveGateway`)

One `DriveGateway` per account is the only code allowed to talk to Google. It applies pacing, retries, auth and error mapping uniformly.

### Pacing and concurrency (per account)

- Token bucket: **8 requests/second, burst 10** for all calls. Google’s per-user quota is 325,000 units per minute and a list call costs 100 units ([limits](https://developers.google.com/workspace/drive/api/guides/quotas)), so this is far inside the limit while staying polite.
- Separate concurrency limits: metadata calls 4 at once, download streams 8 at once, uploads 2 at once.
- One shared `SocketsHttpHandler`: `MaxConnectionsPerServer=16`, `PooledConnectionLifetime=5 min`, HTTP/2 enabled, `AutomaticDecompression=All` for metadata only (never for `alt=media`, or Range offsets break).
- `User-Agent: CloudVault/<version> (gzip)`.

### Retry policy

| Response | Action |
| --- | --- |
| 401 | Refresh token once, retry once; second 401 → `AUTH_REQUIRED` |
| 403 `userRateLimitExceeded` / `rateLimitExceeded`, 429 | Backoff and retry |
| 500, 502, 503, 504, timeouts, connection resets, DNS failures | Backoff and retry |
| 403 `storageQuotaExceeded` | No retry. Op → `BLOCKED`, notify “\<label> is full” |
| 403 on upload while the account has uploaded ≥ 700 GB in the last 24 h | Op → `WAIT_BUDGET` (section 18) |
| 403 `downloadQuotaExceeded` | No retry for 1 h for that file; read fails with `STATUS_IO_DEVICE_ERROR` |
| 403 `cannotDownloadAbusiveFile` | No retry; tell user; never auto-set `acknowledgeAbuse` |
| 403 `insufficientFilePermissions` | No retry; mark item read-only |
| 404 `notFound` | No retry; schedule an immediate change poll for the account |
| 400 | No retry; log request id; op `FAILED` |

Backoff = truncated exponential: wait 2^n seconds plus random jitter up to 1 s, capped at 64 s, as Google recommends ([guide](https://developers.google.com/workspace/drive/api/guides/quotas)). Metadata calls give up after 8 attempts and surface the error; queued operations go to `WAIT_RETRY` and keep retrying forever with the 64 s cap (they are durable).

When any call gets a rate-limit response, the bucket for that account halves its rate for 60 s, then recovers by 1 req/s every 10 s.

### Fields (always use partial responses)

```csharp
public const string FileFields =
  "id,name,mimeType,parents,size,md5Checksum,headRevisionId,version,createdTime,modifiedTime," +
  "trashed,explicitlyTrashed,shortcutDetails(targetId,targetMimeType),webViewLink," +
  "capabilities(canEdit,canDownload,canTrash,canRename),ownedByMe,appProperties";
public const string ListFields   = "nextPageToken,incompleteSearch,files(" + FileFields + ")";
public const string ChangeFields = "nextPageToken,newStartPageToken,changes(changeType,removed,fileId,time,file(" + FileFields + "))";
public const string AboutFields  = "user(emailAddress,permissionId,displayName),storageQuota(limit,usage,usageInDrive,usageInDriveTrash)";
```

### Gateway API (C# interface, implement exactly)

```csharp
public interface IDriveGateway {
  Task<AboutInfo> GetAboutAsync(CancellationToken ct);
  Task<DriveFile> GetFileAsync(string fileId, CancellationToken ct);
  Task<FilePage> ListAllFilesAsync(string? pageToken, CancellationToken ct);   // crawl (section 10)
  Task<string> GetStartPageTokenAsync(CancellationToken ct);
  Task<ChangePage> ListChangesAsync(string pageToken, CancellationToken ct);
  Task<DriveFile> CreateFolderAsync(string parentId, string name, string idemKey, CancellationToken ct);
  Task<DriveFile> UpdateMetadataAsync(string fileId, MetadataPatch patch, CancellationToken ct); // rename, move, trash
  Task<Stream> OpenRangeAsync(string fileId, long offset, long? length, CancellationToken ct); // alt=media + Range
  Task<Uri> StartResumableUploadAsync(UploadTarget target, long size, CancellationToken ct);
  Task<UploadProgress> UploadChunkAsync(Uri session, Stream data, long offset, long size, CancellationToken ct);
  Task<long?> QueryUploadOffsetAsync(Uri session, long size, CancellationToken ct);
  Task<IReadOnlyList<DriveFile>> FindByAppPropertyAsync(string key, string value, CancellationToken ct);
}
```

- Downloads: `GET https://www.googleapis.com/drive/v3/files/{id}?alt=media` with header `Range: bytes=<start>-<end>`. Expect `206`. A `200` means the server ignored Range: read and discard up to the offset only if offset < 1 MiB, else fail and retry.
- All list calls use `pageSize=1000` and `q` filters described in section 10.
- Every write sets `appProperties.cvop=<idempotency_key>` on create, so a lost response can be detected (section 15).
- Every request gets a correlation id logged with the result, never with the token.

## 10. Indexer and change tracking

The index is built once with a flat listing of the whole account, then kept current by polling the Changes API. Folder-by-folder crawling is forbidden: it is roughly 100 times slower.

### 10.1 First crawl

1. `GetStartPageTokenAsync()` **first**, and store it as `accounts.page_token`. Anything that changes during the crawl will then be replayed afterwards.
2. `files.list` with `q="trashed = false"`, `spaces=drive`, `corpora=user`, `pageSize=1000`, `fields=ListFields`, following `nextPageToken`. Store `nextPageToken` in `accounts.crawl_next_page` after each page, so a crawl resumes after a crash.
3. Write each page into a temporary table in one transaction:

```sql
CREATE TABLE crawl_buffer (
  account_id TEXT NOT NULL, drive_id TEXT NOT NULL, parent_drive_id TEXT, json TEXT NOT NULL,
  PRIMARY KEY (account_id, drive_id)
);
```

4. When the last page arrives, build the tree with a recursive CTE starting at `root_file_id`. Insert only items reachable from the root into `items`, folders before children. Items not reachable (“Shared with me” files with no parent in My Drive) are dropped.
5. Run the name mapper (section 11) per folder to fill `win_name` and duplicate suffixes.
6. Clear the buffer, set `crawl_state=DONE`, `state=ACTIVE`, start the `ChangePoller` from the stored token.
7. Report progress over IPC: items listed, pages, elapsed. Expect about 1,000 items per call; an account with 200,000 items needs about 200 calls.

**While the crawl runs**, if the user opens a folder whose children are not yet in `items`, the filesystem asks the Indexer for an on-demand listing: `q="'<folderId>' in parents and trashed = false"`. Those rows are inserted immediately and marked; the final tree build upserts over them.

### 10.2 Change polling

- Every **45 s** per active account: `changes.list(pageToken, pageSize=1000, includeRemoved=true, restrictToMyDrive=true, spaces=drive, fields=ChangeFields)`.
- Also poll **3 s after** any of our own queued operations completes, and when the user clicks **Sync now**.
- Follow `nextPageToken` until `newStartPageToken` appears. Apply each page in one transaction, then store the token in the same transaction. Never store a token before its changes are applied.
- If the token is rejected (400/404), run a **full reconcile**: crawl into `crawl_buffer` again, diff against `items`, apply differences, keep local unsent changes.

### 10.3 Applying one change (the `ChangeProcessor`, pure logic + repository)

Process a page in two passes: folders first, then files, so a new child never arrives before its new parent.

1. `removed=true` or `file.trashed=true` → if we have the item: set `trashed=1`, drop its cache, notify Explorer. If the item has a dirty local file, keep it and record a `REMOTE_DELETED` conflict (section 16).
2. Item is new and its parent is known → insert.
3. Parent is unknown → call `files.get` on the parent and walk up (max 20 levels) until reaching a known item or the root. Insert the chain if it reaches root; otherwise ignore (the file is outside My Drive). If an existing item now has an unknown parent outside My Drive, treat it as removed.
4. Existing item → if `file.version <= items.version`, skip (this is the echo of our own write). Otherwise update name, parent, size, md5, times.
5. If `headRevisionId` changed: delete its `cache_files` entry (not pinned files: re-download them in the background). If a dirty local file exists, record a `REMOTE_CHANGED` conflict.
6. Re-run the name mapper for every folder whose children changed.
7. Collect the affected Windows paths and send WinFsp change notifications after commit (`FspFileSystemNotify` through the .NET host’s notify API) so open Explorer windows refresh without a manual F5.

### 10.4 Quota refresh

`about.get` with `AboutFields` every 10 minutes, after every 1 GB uploaded, and after a delete of over 1 GB. Write all four numbers into `accounts`.

## 11. Name and path mapping (`NameMapper`)

Drive allows names Windows cannot show, and allows several files with the same name in one folder. The `NameMapper` turns every Drive name into a unique, valid, **stable** Windows name, and back. It is pure logic and MUST have full unit tests before Phase 1 ends.

### 11.1 Character encoding (port of rclone `lib/encoder`)

| Drive character | Windows shows | Code point |
| --- | --- | --- |
| `<` `>` `:` `"` `/` `\` `\|` `?` `*` | ＜ ＞ ： ＂ ／ ＼ ｜ ？ ＊ | U+FF1C, FF1E, FF1A, FF02, FF0F, FF3C, FF5C, FF1F, FF0A |
| Control chars 0x01–0x1F | ␁…␟ | U+2401–U+241F |
| Trailing space | ␠ | U+2420 |
| Trailing period | ． | U+FF0E |
| A name that is exactly `.` or `..` | ． / ．． | U+FF0E |
| A substitute character that is really in the Drive name | prefixed with ‛ | U+201B quote character |

- Decoding (Windows → Drive) is the exact inverse. Round-trip property test: `Decode(Encode(x)) == x` for random Unicode strings, 100,000 cases.
- Reserved device names (`CON`, `PRN`, `AUX`, `NUL`, `COM0`–`COM9`, `LPT0`–`LPT9`, case-insensitive, with or without extension): append `＿` (U+FF3F) to the base name: `CON.txt` → `CON＿.txt`.
- A Windows name longer than 255 UTF-16 units: keep the first 240 units of the base, add `~` + 6 hex chars of SHA-1(drive\_id) + extension. Store the real name in `drive_name`; renames from Windows always set `drive_name`.

### 11.2 Duplicates in one folder

- Group siblings by `win_name_key` (encoded name, `ToUpperInvariant()`), because Windows is case-insensitive and Drive is not.
- In each group, the oldest by (`created_time`, `drive_id`) keeps the plain name. Others get `  (2) `, `  (3) `… inserted before the last extension: `photo.jpg`, `photo (2).jpg`.
- **Stability:** once an item has a suffix, it keeps it for as long as it exists, even if the original is deleted. Only new arrivals get new numbers (the next unused one). Otherwise open files and paths in apps change under the user.
- If a suffixed name collides with a real file of that name, keep counting.

### 11.3 Google-native files and shortcuts

These have no downloadable content. They are shown as Windows Internet Shortcut files, read-only, whose content is generated on read:

```text
[InternetShortcut]
URL=<webViewLink>
```

| mimeType | Windows name | Opens |
| --- | --- | --- |
| `application/vnd.google-apps.document` | `<name>.gdoc.url` | Google Docs in browser |
| `application/vnd.google-apps.spreadsheet` | `<name>.gsheet.url` | Sheets |
| `application/vnd.google-apps.presentation` | `<name>.gslides.url` | Slides |
| `application/vnd.google-apps.drawing` / `form` / other `google-apps.*` (not folder, not shortcut) | `<name>.gdraw.url` / `.gform.url` / `.gapp.url` | Drive web |
| `application/vnd.google-apps.shortcut` | `<name>.url` | `https://drive.google.com/open?id=<targetId>` |

Explorer hides the `.url` extension, so the user sees `Budget.gsheet`. These items can be renamed, moved and deleted (metadata ops on the Drive object), but writing to them fails with `STATUS_ACCESS_DENIED`. Shortcuts are never followed, so no loops are possible.

### 11.4 Path resolution

- `\` lists account roots (from `accounts`, not paused-hidden).
- `\<label>\a\b.txt` → account by label (case-insensitive), then walk `items` by (`parent_item_id`, `win_name_key`) using `ix_items_child`.
- Keep an LRU cache of 50,000 path → `item_id` entries, invalidated on any rename or move under that path prefix.

## 12. WinFsp filesystem (`CloudVaultFileSystem`)

The filesystem answers every metadata request from SQLite, reads data from staging or the block cache, and turns changes into queued operations. It never calls Google to change anything.

### 12.1 Host configuration

Subclass `Fsp.FileSystemBase`. Set on the `FileSystemHost` before `Mount`:

| Property | Value | Why |
| --- | --- | --- |
| `Prefix` | `\cloudvault\vault` | Makes it a **network drive** (no Recycle Bin, Explorer treats it as remote, Windows Search skips it) |
| `FileSystemName` | `CloudVault` | Shown in drive properties |
| `VolumeLabel` (in `GetVolumeInfo`) | `CloudVault` | Shown as “CloudVault (Z:)” |
| `SectorSize` / `SectorsPerAllocationUnit` | 4096 / 1 |  |
| `MaxComponentLength` | 255 |  |
| `CaseSensitiveSearch` / `CasePreservedNames` / `UnicodeOnDisk` | false / true / true | Windows semantics |
| `PersistentAcls`, `ReparsePoints`, `NamedStreams`, `ExtendedAttributes` | false | Not supported by Drive |
| `PostCleanupWhenModifiedOnly` | true | Fewer callbacks |
| `PassQueryDirectoryPattern` | true | Filter in SQL |
| `FileInfoTimeout` | 1000 ms | Kernel caches metadata 1 s; we send notifications for remote changes |
| `FlushAndPurgeOnCleanup` | false | Let Windows cache data |

Mount with `host.Mount("Z:")` (letter from config). If the letter is taken, try the configured fallback list (`Y:`, `X:`, `W:`) and tell the user.

### 12.2 Volume information

- `TotalSize` = sum of `quota_limit` of connected accounts; `FreeSize` = sum of each account’s `max(0, limit − usage − pending_upload_bytes)`. This is the combined number for display only. Explorer shows the full combined capacity, which fixes Drive for desktop’s small-capacity problem.
- Because Explorer checks free space for the whole drive, **per-account space is enforced at file level**: `Create`, `SetFileSize` and `Write` inside account A return `STATUS_DISK_FULL` when the new size would exceed A’s free space (including queued uploads). The user then sees a normal “not enough space” dialog for that folder.

### 12.3 Security

Return one fixed security descriptor for every file and folder: `O:<userSid>G:<userSid>D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;<userSid>)`. Ignore `SetSecurity` (return success). Read-only items (Google-native files, `canEdit=false`) get `FILE_ATTRIBUTE_READONLY`.

### 12.4 Attributes and times

- Folders: `FILE_ATTRIBUTE_DIRECTORY`. Files: `FILE_ATTRIBUTE_ARCHIVE`.
- Files not fully cached and not pinned: also `FILE_ATTRIBUTE_OFFLINE`, so Explorer skips thumbnail and property extraction instead of reading every file in a folder. Phase 0 MUST confirm this stops thumbnail reads; if it does not, also test `FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS` (config `attributes.markUncachedOffline`).
- `CreationTime` = Drive `createdTime`, `LastWriteTime` = `ChangeTime` = Drive `modifiedTime`, `LastAccessTime` = `LastWriteTime`.
- `IndexNumber` = `item_id`. `AllocationSize` = size rounded up to 4096.

### 12.5 Operation mapping

| WinFsp callback | Behaviour |
| --- | --- |
| `GetSecurityByName` | Resolve path from index; not found → `STATUS_OBJECT_NAME_NOT_FOUND` |
| `Open` | Resolve, create a handle context `{itemId, grantedAccess, stagingRef?}` and count it in `open_handles`. No network |
| `Create` (file) | Check name is valid and free. Insert `items` row (`local_state=LOCAL_NEW`, `drive_id=NULL`), create empty staging file. Temp-pattern names become local-only (section 14.3) |
| `Create` (folder) | Insert row, enqueue `CREATE_FOLDER`. Children created before it finishes get ops that `depends_on` it |
| `Overwrite` | Truncate staging to 0 (no download needed), mark dirty |
| `Read` | Staging copy if present → generated `.url` content for Google-native → otherwise `BlockCache.ReadAsync` (section 13). Return `STATUS_PENDING` and complete asynchronously when waiting on the network |
| `Write` / `SetFileSize` | First write to a synced file: materialise staging (copy from cache if complete, else download the full file into staging, showing progress in Tray). Then write, mark dirty, set `LOCAL_MODIFIED` |
| `Flush` | Flush the staging file to disk. No network |
| `Cleanup` (last handle, not delete) | If dirty: start the upload debounce (section 14). Decrement `open_handles` |
| `Cleanup` with delete flag | `LOCAL_NEW` never uploaded → cancel its ops and remove locally. Otherwise hide from listings now (`local_state=LOCAL_DELETED`) and enqueue `TRASH` |
| `CanDelete` | Folder with visible children → `STATUS_DIRECTORY_NOT_EMPTY`; read-only parent → `STATUS_ACCESS_DENIED` |
| `Rename` same account | Update `parent_item_id`, `drive_name`, `win_name` now; enqueue `RENAME` or `MOVE`. With `ReplaceIfExists` → safe-save logic (section 14.2) |
| `Rename` across accounts | Return **`STATUS_NOT_SAME_DEVICE`**. Explorer then copies and deletes, which our normal paths handle safely (section 16) |
| `Rename` of an account root | Rename the label only (no Drive call) |
| `SetBasicInfo` | Store new `LastWriteTime` as `modified_time`; enqueue a debounced (5 s) `RENAME`-kind metadata patch with `modifiedTime`. Ignore other attribute changes except read-only |
| `ReadDirectory` | `SELECT … FROM items WHERE parent_item_id=? AND trashed=0 AND local_state<>'LOCAL_DELETED' ORDER BY win_name_key`, paged by marker; pattern filter in SQL |
| `GetVolumeInfo` | Section 12.2 |

### 12.6 Names that are never uploaded

`Thumbs.db`, `desktop.ini`, `ehthumbs.db`, `$RECYCLE.BIN`, `System Volume Information`: `Create` returns `STATUS_ACCESS_DENIED`. Office lock files `~$*` are allowed but **local-only**: never uploaded, removed when the last handle closes (Word and Excel need them, or they open documents read-only).

## 13. Read path: streaming and block cache

A file opens instantly and downloads only the parts an app reads. Downloaded parts are kept in a sparse cache file, so a 15 GB video shows its full size but uses disk only for what was watched.

### 13.1 Cache files

- Path: `cache\<account_id>\<drive_id>.<head_revision_id>.bin`.
- Created with `FSCTL_SET_SPARSE` (via `DeviceIoControl`) and `SetLength(size)`, so it uses no space until written. Refuse to start if the cache folder is not on NTFS.
- Block size **1 MiB**. The present-blocks bitmap lives in memory while the file is open and is written to `cache_blocks` at most every 2 s and on close.
- Physical bytes used = `bytes_present`; the dashboard and the evictor use this, not the logical size.

### 13.2 Serving a read

```text
Read(item, offset, length):
  blocks = floor(offset/1MiB) .. floor((offset+length-1)/1MiB)
  if all blocks present: read from cache file, done
  for each missing block: await Fetcher.Ensure(block)   // single-flight per block
  read from cache file
```

- Small files (size ≤ 8 MiB): the first read fetches the whole file in one request.
- Update `last_access` and `access_count` at most once per minute per file.

### 13.3 The fetcher (per open file)

- Keeps up to **4 open HTTP range streams** per file (8 per account in total). Each stream has a current position.
- A missing block is served by an existing stream if the block starts within 4 MiB ahead of the stream’s position (read forward and keep those bytes too). Otherwise open a new stream at that block; if 4 are open, close the least recently used.
- **Chunked ranges with growth:** each HTTP request asks for `bytes=start-(start+chunk-1)`. `chunk` starts at 16 MiB and doubles on each sequential continuation up to 256 MiB. A seek resets it to 16 MiB for that stream.
- **Read-ahead:** after serving a sequential read, keep fetching up to 32 MiB beyond the last requested byte (configurable 0–256 MiB). Stop read-ahead when no read has arrived for 10 s.
- Media players often read the end of the file first (index data). This naturally opens a second stream; no special case needed.
- Every byte received is written to the cache file before its bits are set. Never set a bit before the data is flushed to the file.

### 13.4 Timeouts and errors

- Account `OFFLINE` or `AUTH_REQUIRED`: uncached read fails immediately with `STATUS_DEVICE_NOT_READY` (apps show “device not ready” instead of freezing).
- No bytes received for 30 s on a stream: abort it and retry from the same block (up to 3 times). A read waiting more than 120 s in total fails with `STATUS_IO_TIMEOUT`.
- Account paused: reads of uncached data still work (pause stops sync, not access). Config `pause.blocksReads=false`.

### 13.5 Revisions and verification

- The cache belongs to one `head_revision_id`. When the change processor sees a new revision, it deletes the old cache file once no handle uses it. Handles opened on the old revision that then need an uncached block fail with `STATUS_FILE_INVALID`; new opens use the new revision.
- When all blocks of a file are present, compute MD5 in the background and compare with `items.md5`. Match → `complete=1, verified=1`. Mismatch → delete the cache file, log a warning, and the next read refetches.
- Google-native files have no md5 and no cache file.

## 14. Write path: staging, safe-save detection, uploads

Every write goes to a full local copy in `staging\` first; the upload happens later from the queue. A saved document must keep its Drive file ID, so its version history and share links survive.

### 14.1 Staging and the upload trigger

- A staging file is a normal full copy (`staging\<guid>.bin`), tracked in `local_files` with the `base_revision_id` it started from.
- Upload trigger: the last handle has closed **and** no write for **5 s**. Then enqueue `UPLOAD_NEW` or `UPLOAD_UPDATE` (one pending upload per item: a newer trigger replaces a pending one that has not started).
- A file that stays open and dirty (logs, databases): if it has been dirty for 10 min and idle for 60 s, upload a snapshot copy. Config `upload.openFileSnapshotMinutes=10`.
- Writes during a running upload are allowed. When the upload finishes, if the file changed after the snapshot, enqueue another `UPLOAD_UPDATE`.

### 14.2 Safe-save detection (`SafeSaveDetector`)

Apps like Word, Excel, Photoshop and Notepad++ save by writing a new file and swapping names. Uploaded naively, every save would create a new Drive file, lose version history, and break share links. The rule below turns any swap into one content update of the original Drive file.

**Hold window.** When a synced item (one with a `drive_id`) in folder F is renamed away from name N, or deleted, do not enqueue its remote op yet. Record a tombstone `(F, N_key) → drive_id` for **10 s**.

**Transfer.** If, within the window, any item gets name N in folder F (created there, or renamed onto N, including `Rename` with `ReplaceIfExists`):

1. Move the `drive_id`, `head_revision_id`, `version` and `md5` from the old item to the new item. The new item becomes `LOCAL_MODIFIED` with `base_revision_id` = the old item’s revision.
2. The old item loses its `drive_id` and becomes local-only. Cancel its held rename or trash op.
3. Enqueue `UPLOAD_UPDATE` for the new item (normal debounce).
4. If the old local-only item is deleted later, nothing happens remotely. If it still exists 60 s after its last handle closed, enqueue it as `UPLOAD_NEW` (it was a real file).

**Direct replace.** `Rename(Y → N, ReplaceIfExists)` where synced item X has name N: same transfer from X to Y immediately; X’s local data is dropped; no trash op.

**Window expires with no transfer.** Enqueue the held rename or trash normally.

The patterns this covers, which MUST each have a unit test and a compat test (section 26):

| App style | Sequence |
| --- | --- |
| Word / Excel | write `~WRL0003.tmp` → rename `a.docx` → `~WRL0001.tmp` → rename `~WRL0003.tmp` → `a.docx` → delete `~WRL0001.tmp` |
| Atomic replace | write `a.txt.tmp` → `MoveFileEx(a.txt.tmp, a.txt, REPLACE_EXISTING)` |
| Backup rename | rename `a.txt` → `a.txt.bak` → create `a.txt` → write → delete `a.txt.bak` |
| Delete then rename | delete `a.psd` → rename `a.psd.tmp` → `a.psd` |
| Browser download | create `x.zip.crdownload` → write → rename to `x.zip` (becomes one `UPLOAD_NEW`) |

### 14.3 Local-only temp files

Names matching `upload.tempPatterns` are created local-only and are not uploaded unless they survive 60 s after their last handle closes without being renamed to a normal name. Default patterns: `~$*`, `~*.tmp`, `*.tmp`, `.~lock.*#`, `*.swp`, `*.swx`, `*.crdownload`, `*.part`, `*.partial`, `*.!ut`. They still count toward the per-account free-space check.

### 14.4 Resumable upload protocol

- **Start new file:** `POST https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&fields=<FileFields>` with JSON `{name, parents:[parentDriveId], modifiedTime, appProperties:{cvop:<idempotency_key>}}` and headers `X-Upload-Content-Length`, `X-Upload-Content-Type` (from extension; default `application/octet-stream`).
- **Start update:** first `files.get(id, fields=headRevisionId,trashed)`. If `headRevisionId` differs from `base_revision_id` → conflict (section 16), do not upload over it. Else `PATCH https://www.googleapis.com/upload/drive/v3/files/{id}?uploadType=resumable` with `{modifiedTime}`.
- Store the session URI (from the `Location` header) in `operations.upload_session_uri` **before** sending data.
- Send chunks of **64 MiB** (must be a multiple of 256 KiB; config 8–256 MiB) with `Content-Range: bytes a-b/total`. `308` = continue from the `Range` header’s end + 1. Store `upload_offset` after each chunk.
- Resume after crash or network loss: `PUT <session>` with empty body and `Content-Range: bytes */<total>`. `308` gives the offset; `200`/`201` means already finished; `404`/`410` means the session expired → start a new session from 0.
- Compute MD5 while reading the bytes. Compare with the response’s `md5Checksum`. Mismatch → one full re-upload; second mismatch → `FAILED` with a visible error. The staging file is kept either way.
- On success, in one transaction: update `items` (drive\_id, md5, head\_revision\_id, version, size, `local_state=SYNCED`), set `local_files.dirty=0`, add the bytes to `upload_ledger`. Then **move the staging file into the cache** as a complete, verified cache file for the new revision, so the file is not downloaded again.

## 15. Operation queue, idempotency and crash recovery

Every change to Drive is a row in `operations` before anything is sent. A crash, reboot or network loss at any moment must leave the system able to finish the work without duplicates and without loss.

### 15.1 Operation kinds and payloads (JSON in `operations.payload`)

| Kind | Payload | Drive call |
| --- | --- | --- |
| `CREATE_FOLDER` | `{parentItemId, name}` | `files.create` (folder mime) |
| `UPLOAD_NEW` | `{parentItemId, name, stagingPath, size}` | resumable create |
| `UPLOAD_UPDATE` | `{driveId, stagingPath, size, baseRevisionId}` | resumable update |
| `RENAME` | `{driveId, newName?, modifiedTime?}` | `files.update` |
| `MOVE` | `{driveId, oldParentDriveId, newParentItemId, newName?}` | `files.update` with `addParents`/`removeParents` |
| `TRASH` | `{driveId}` | `files.update {trashed:true}` |
| `UNTRASH` | `{driveId}` | `files.update {trashed:false}` (GUI “Restore”) |
| `XACCOUNT_COPY` | `{srcItemId, dstParentItemId, deleteSource}` | download + `UPLOAD_NEW` on destination (section 16) |

Parent references use `item_id`, resolved to a `drive_id` when the op runs, because a new parent may not have a Drive ID yet. An op whose parent has no `drive_id` waits (`depends_on`).

### 15.2 Scheduling

- Per account: **2 upload workers** and **2 metadata workers**. Ops on the same `item_id` run strictly in creation order; different items run in parallel.
- A worker picks `state IN ('PENDING','WAIT_RETRY') AND next_attempt <= now AND account not paused AND dependency DONE`, oldest first; small metadata ops before uploads.
- States: `PENDING → RUNNING → DONE`. Retryable failure → `WAIT_RETRY` with `next_attempt = now + backoff`. Out of daily upload budget → `WAIT_BUDGET`. Account full → `BLOCKED` (resumes when quota refresh shows space). Unrecoverable → `FAILED` (shown in GUI with Retry and Discard). User cancel → `CANCELLED`.
- **Pause:** workers stop taking new ops. A running upload finishes its current chunk, keeps its session URI, and goes back to `PENDING`. Resume continues from the stored offset.
- `DONE` rows older than 7 days are deleted; their summary stays in `history`.

### 15.3 Coalescing (before an op starts)

- Two pending `RENAME`/`MOVE` ops on one item → keep one with the final values.
- `CREATE_FOLDER` or `UPLOAD_NEW` followed by `TRASH` before it ran → cancel both.
- `TRASH` on a folder while `TRASH` ops for its descendants are pending → cancel the descendants (Drive trashes the contents with the folder). Explorer deletes children one by one, so this turns 10,000 calls into one.
- A newer `UPLOAD_UPDATE` replaces a pending one that has not started.

### 15.4 Idempotency

- `RENAME`, `MOVE`, `TRASH`, `UNTRASH` set absolute values, so repeating them is harmless.
- Creates (`CREATE_FOLDER`, `UPLOAD_NEW`) carry `appProperties.cvop = idempotency_key`. Before retrying a create that may have succeeded (attempts > 0, no `drive_id` recorded), search: `q="appProperties has { key='cvop' and value='<key>' } and trashed=false"`. Found → adopt that file and mark `DONE`. Never create twice.
- A resumable upload whose session reports complete (`200`/`201` on the status query) is adopted, not re-sent.

### 15.5 Crash recovery at startup (before mounting)

1. `RUNNING` ops → `PENDING` (session URI and offset are kept).
2. Every `local_files` row with `dirty=1` and no pending upload op → enqueue one.
3. Staging files on disk with no `local_files` row → move to `staging\recovered\` and list them in the GUI under **Recovered files** (open, save elsewhere, or discard). Never delete them automatically.
4. `local_files` rows whose staging file is missing: if `dirty=1`, mark the item `CONFLICT` with reason “local copy lost” and notify; else delete the row.
5. `cache_files` rows with a missing file → delete the row. Cache files with no row → delete the file.
6. Mount.

If the database cannot be opened and no backup works: start empty, re-crawl every account, and run step 3 on the whole staging folder. The staging folder is never cleared automatically under any circumstance.

## 16. Deletes, moves, cross-account transfers and conflicts

A delete is always a move to Drive Trash, a same-account move never transfers data, and a conflict always keeps both versions.

### 16.1 What each Explorer action becomes

| User action | Remote result |
| --- | --- |
| Delete file or folder on Z: | `TRASH` (recoverable from Drive Trash for 30 days, or from the GUI’s Trash view) |
| Shift+Delete | Same as Delete. Explorer’s “permanently delete” wording is a Windows message; we still trash |
| Rename, or move within one account | `RENAME` / `MOVE` metadata update; no bytes transferred |
| Copy within one account | Read + `UPLOAD_NEW` (v1). Server-side `files.copy` MAY be added later |
| Copy from Z: to a local disk | Reads only (streams through the cache) |
| Move from Z: to a local disk | Explorer copies, then deletes → `TRASH` |
| Copy from a local disk to Z: | `UPLOAD_NEW` per file, `CREATE_FOLDER` per folder |
| Move from a local disk to Z: | Upload; Explorer deletes the local file only after our `Write`/`Close` succeed. Data is safe in staging until upload |
| Drag from `Z:\A\` to `Z:\B\` (move between accounts) | `Rename` returns `STATUS_NOT_SAME_DEVICE` → Explorer copies then deletes → move guard below |

### 16.2 Move guard for cross-account moves

Explorer deletes the source as soon as its copy has been written to our staging, before the destination upload finishes. To keep the original until the copy is safe on Google:

- When a file in account A is deleted within 120 s of being fully read, and a `LOCAL_NEW` file with the same name and size was created in another account B within those 120 s, link them: A’s `TRASH` op gets `depends_on` = B’s `UPLOAD_NEW`.
- If B’s upload ends `FAILED` or `CANCELLED`, A’s trash is cancelled and the file reappears in A’s folder; notify the user.
- Folders: the guard applies per file; the folder trash coalesces after all its children’s guards clear.

The dashboard also offers **Move to account…** on a selection, which runs `XACCOUNT_COPY` with `deleteSource=true`: download to staging, upload to B, check B’s `md5Checksum` equals A’s, then trash A. This is the recommended path for large moves.

### 16.3 Conflicts

| Situation | Detected | Result |
| --- | --- | --- |
| Local edits pending; file changed on Drive (`REMOTE_CHANGED`) | `UPLOAD_UPDATE` pre-check or change processor | Local content uploaded as a new file `<name> (conflict <COMPUTERNAME> <yyyy-MM-dd HHmm>).<ext>` in the same folder. The original item takes the remote version. Notification + row in `conflicts` |
| Local edits pending; file trashed or deleted on Drive (`REMOTE_DELETED`) | Change processor | Local content uploaded as a new file with the original name in the same folder. Notify |
| Local new files inside a folder that was trashed on Drive | Upload finds parent trashed | Recreate the path under `<account root>\CloudVault Recovered\<original path>` and upload there. Notify |
| Renamed locally and remotely | Change processor sees pending local `RENAME` | Local pending rename is applied after, so local wins |
| Same file edited in two apps on this PC | Not a conflict | Last close wins (normal Windows behaviour) |

The GUI’s **Conflicts** list shows each row with Open both, Keep mine, Keep theirs, Keep both (default; just dismiss). “Keep mine” uploads the conflict copy’s content over the original and trashes the copy; “Keep theirs” trashes the copy.

### 16.4 Permanent deletion

Only the GUI’s per-account **Trash** view (listed on demand with `q="trashed=true"`) can delete forever, one selection at a time, after a confirmation that names the files and says it cannot be undone. The app never calls `emptyTrash`.

## 17. Offline pinning and cache eviction

Pinned items are fully downloaded and never evicted; everything else in the cache is evicted least-recently-used when limits are hit. Unsent local changes are never evicted.

### 17.1 Pinning

- Pin a file: insert into `pins`; `PinManager` downloads every missing block (normal fetcher, low priority: max 2 pinned downloads per account, never faster than the bandwidth limit for background work).
- Pin a folder (`recursive=1`): applies to all current and future descendants. New files arriving in a pinned folder (local or remote) are downloaded automatically.
- A file is “pinned” if it, or any ancestor, has a `pins` row. Compute this with a recursive CTE, cached per folder.
- Remote revision change on a pinned file → download the new revision in the background; keep the old cache file until the new one is complete and verified, then swap.
- Before pinning, the GUI shows the total bytes still to download and refuses if that exceeds free local disk minus `cache.minFreeDiskGb`.
- Unpin: delete the `pins` row. Data stays as normal cache and becomes eligible for eviction.
- Pinned and fully verified files lose `FILE_ATTRIBUTE_OFFLINE` (section 12.4), so Explorer treats them as normal local files.

### 17.2 Where pinning is controlled

- **Explorer right-click menu** (Phase 6): “Always keep on this PC” / “Free up space”, implemented as an `IExplorerCommand` shell extension in `CloudVault.ShellExt`, registered for `Z:` paths only. It calls Core over the pipe. On Windows 11, register it through a sparse package so it appears in the modern menu.
- **Dashboard → Offline files** page: list of pins with size, progress, and Unpin.
- Do not use icon overlays (Windows allows only about 15 and OneDrive takes most). Status is shown by the Offline attribute and in the dashboard.

### 17.3 Eviction (`CacheEvictor`, every 5 minutes and whenever a write to the cache would cross a limit)

- Limits: `cache.maxSizeGb` (default 100) on the sum of `bytes_present` for unpinned files, and `cache.minFreeDiskGb` (default 30) on the cache drive.
- Candidates: cache files that are not pinned, have no open handles, and are not referenced by `local_files`.
- Order: oldest `last_access` first. Evict until 90% of the size limit and the free-space floor are met.
- Evicting = delete the cache file and its rows. Optional `cache.maxAgeDays` (default 0 = off) evicts unused files older than N days.
- If limits cannot be met because everything is pinned or dirty, show a warning; never evict those.
- Staging files are not cache and are never evicted. They are deleted only after their upload is `DONE` and moved into the cache, or after the user discards them.

## 18. Limits: uploads, API quotas and billing tiers

The app must plan around Google’s limits instead of failing on them. The binding one in practice is 750 GB of uploads per account per day.

### 18.1 Google limits that apply

| Limit | Value | Source |
| --- | --- | --- |
| Upload + copy per user per 24 h | 750 GB; after hitting it, no more uploads or copies for 24 h | [Drive API limits](https://developers.google.com/workspace/drive/api/guides/quotas) |
| Largest file upload | 5 TB | same |
| Largest file copy | 750 GB | same |
| API quota per user per project | 325,000 units/min | same |
| API quota per project | 1,000,000 units/min | same |
| Cost per call | read 5, list 100, edit 50, download 200 units | same |
| Egress per project per day | 1 TiB, not yet enforced | same |
| Items directly in one folder (not root) | 500,000 | [Workspace limits](https://support.google.com/a/answer/172541) |
| Folder nesting | 100 levels | same |

### 18.2 Upload budget (`UploadBudget`)

- Rolling 24 h window per account from `upload_ledger`. Soft budget `uploads.dailyBudgetGb` = **740** (a margin under 750).
- Before an upload starts: if `used_24h + file_size > budget`, set the op to `WAIT_BUDGET` with `next_attempt` = when enough old ledger rows age out. Exception: if `used_24h` is under 1 GB, start it anyway (Google lets the one file that crosses the limit finish).
- If Google still rejects uploads with 403 rate-limit errors 5 times in a row while `used_24h ≥ 700 GB`, treat the account as out of budget for 24 h from the first rejection.
- Dashboard shows per account: “Uploaded today: 512 / 740 GB, resets in 6 h 12 min”. Bulk copies of terabytes therefore take days; the queue view shows the estimated finish.

### 18.3 API quota

At 8 requests/s per account (section 9) the worst case is 8 × 60 × 200 = 96,000 units/min per account even if every call were a download. That is under the per-user limit, and four accounts together are under the per-project limit. No further work is needed beyond the backoff in section 9.

### 18.4 Billing tiers

From April 1, 2027, Google bills Workspace API usage only for projects enrolled in the Scaled Tier; usage on the Standard Tier never produces a charge ([pricing](https://developers.google.com/workspace/guides/quota-pricing)). CloudVault’s project stays on the Standard Tier with no billing account (section 5). The README must say: “Never link a billing account to the CloudVault project.”

### 18.5 Egress watch

Count bytes downloaded per Pacific-time day across all accounts (they share one Cloud project). At 900 GiB, show a warning in the tray. If Google begins enforcing the 1 TiB limit, downloads will start failing with quota errors; the retry policy already backs off. Do not split accounts across several Cloud projects to avoid this.

## 19. Core IPC API

Tray, the shell extension and any future tool talk to Core only through one named pipe using JSON-RPC 2.0 (`StreamJsonRpc`). Contracts live in `CloudVault.Contracts`.

### 19.1 Transport and security

- Pipe name: `CloudVault.Core.<current user SID>`. Create it with `PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous` and a `PipeSecurity` that grants access only to the current user’s SID.
- On connect, get the client PID (`GetNamedPipeClientProcessId`) and check that the client exe is in the CloudVault install folder. Reject others. This stops other programs from triggering deletes or reading account data.
- Max 8 concurrent clients. Every call has a 30 s timeout except streaming subscriptions.

### 19.2 Methods

```csharp
public interface ICoreApi {
  // status
  Task<CoreStatus> GetStatusAsync();                       // mount letter, global paused, versions, warnings
  Task<IReadOnlyList<AccountInfo>> GetAccountsAsync();     // label, email, state, paused, quota (4 numbers), uploaded today, queue counts
  // sync control
  Task PauseAllAsync(); Task ResumeAllAsync();
  Task PauseAccountAsync(string accountId); Task ResumeAccountAsync(string accountId);
  Task SyncNowAsync(string? accountId);
  // accounts
  Task<string> BeginAddAccountAsync();                     // returns flow id; opens browser
  Task ReauthenticateAsync(string accountId);
  Task<DisconnectPreview> PreviewDisconnectAsync(string accountId);
  Task DisconnectAsync(string accountId, bool discardUnsent);
  Task RenameAccountLabelAsync(string accountId, string label);
  Task ImportOAuthClientAsync(string jsonPath);
  // queue
  Task<QueuePage> GetQueueAsync(string? accountId, string? stateFilter, int skip, int take);
  Task RetryOperationAsync(long opId); Task CancelOperationAsync(long opId);
  Task<HistoryPage> GetHistoryAsync(string? accountId, int skip, int take);
  // cache and pins
  Task<CacheStats> GetCacheStatsAsync();
  Task PinAsync(string windowsPath); Task UnpinAsync(string windowsPath);
  Task<IReadOnlyList<PinInfo>> GetPinsAsync();
  Task FreeUpSpaceAsync(string windowsPath);               // evict cache under path (not pinned, not dirty)
  Task<PathStatus> GetPathStatusAsync(string windowsPath); // for the shell menu: pinned? cached %? dirty?
  // conflicts, recovery, trash
  Task<IReadOnlyList<ConflictInfo>> GetConflictsAsync();
  Task ResolveConflictAsync(long conflictId, ConflictChoice choice);
  Task<IReadOnlyList<RecoveredFile>> GetRecoveredFilesAsync();
  Task<TrashPage> ListTrashAsync(string accountId, string? pageToken);
  Task RestoreFromTrashAsync(string accountId, string driveId);
  Task<DeletePreview> PreviewDeleteForeverAsync(string accountId, IReadOnlyList<string> driveIds); // returns token + names
  Task DeleteForeverAsync(string accountId, IReadOnlyList<string> driveIds, string confirmationToken);
  Task MoveToAccountAsync(IReadOnlyList<string> windowsPaths, string targetAccountId, string targetFolderPath);
  // settings and diagnostics
  Task<Settings> GetSettingsAsync(); Task UpdateSettingsAsync(Settings s);
  Task<string> ExportDiagnosticsAsync();                   // zip path, secrets redacted
  Task ExitCoreAsync();
}
```

### 19.3 Events (server → client notifications)

`StatusChanged`, `AccountChanged(accountId)`, `TransferProgress(opId, bytesDone, bytesTotal, bytesPerSec)` (at most 4 per second per op), `QueueChanged(accountId)`, `ConflictDetected`, `Notification(level, title, body, action?)`.

`DeleteForeverAsync` requires a `confirmationToken` that the Tray gets from a confirm dialog’s call to `PreviewDeleteForeverAsync` (returns the token and the file list); tokens expire after 60 s. Core rejects calls without a valid token.

## 20. Tray app and dashboard

The tray icon is the main control: one click pauses or resumes all sync. The dashboard opens on demand and can be closed at any time without affecting the drive.

### 20.1 Tray icon

| Icon state | When |
| --- | --- |
| Synced (cloud with tick) | All accounts `ACTIVE`, queue empty |
| Syncing (cloud with arrows) | Any op `RUNNING`, crawl or pin download in progress |
| Paused (cloud with pause bars) | Global pause on |
| Attention (cloud with !) | Any account `AUTH_REQUIRED`, `ERROR`, full, `FAILED` ops, or unresolved conflicts |
| Offline (cloud with slash) | All accounts `OFFLINE` |

- **Left click: toggle Pause / Resume all** (config `tray.leftClick`: `togglePause` default, or `openFlyout`). A short toast confirms “Sync paused” / “Sync resumed”.
- **Double click:** open the dashboard.
- **Tooltip:** “CloudVault — 4 accounts, 3 uploads (42 MB/s)”.
- **Right-click menu:** Pause sync / Resume sync → Open Z: → Open dashboard → per-account submenu (Pause/Resume, Sync now, Sign in again when needed) → Settings → Exit CloudVault (asks: “Stop the drive too?” Yes stops Core; No closes only the tray).
- Tray reconnects to Core automatically; if Core is not running it shows a grey icon with “Start CloudVault”.

### 20.2 Dashboard pages (WPF, Fluent theme, follows Windows light/dark)

1. **Overview.** One card per account: label, email, state chip, Pause toggle, a stacked bar (Drive files / Gmail + Photos / Trash / Free) using the four `about.get` numbers, “Uploaded today x / 740 GB”, queue counts. A smaller card labelled **“Combined (each account’s space is separate)”** shows the sums. Local cache card: cache used, pinned, staging, free disk.
2. **Transfers.** Active transfers with file, account, progress, speed, ETA; queued list; failed list with Retry / Discard; bandwidth limit quick-set.
3. **Activity.** `history` table, filter by account and type, last 30 days.
4. **Offline files.** Pins with size, progress, Unpin; button “Pin a folder…”.
5. **Conflicts & recovered.** Section 16.3 actions; recovered staging files (Open, Save as…, Discard).
6. **Trash.** Per account, list Drive Trash on demand; Restore; Delete forever (confirmation).
7. **Accounts.** Add account, Sign in again, Rename label, Disconnect (section 8 dialog), Import OAuth client.
8. **Settings.** Every key of section 24 with a sensible control; “Open logs folder”; “Export diagnostics”.

Rules: the dashboard never blocks on Core calls (all async, spinners after 300 ms); numbers update from events, not polling faster than every 2 s; sizes use binary units with one decimal (“2.4 TB” means TiB; label units as Windows does).

### 20.3 Notifications

Use Windows toast notifications (package `Microsoft.Toolkit.Uwp.Notifications`, add it to section 4’s list) for: account needs sign-in, account full, upload budget reached, conflict created, recovered files found, Core crashed and restarted. Never toast for routine success. Respect Windows Focus Assist.

## 21. Startup, installer and updates

Core starts at logon from a Task Scheduler task, Core and Tray restart each other if either dies, and one installer sets up WinFsp plus CloudVault.

### 21.1 Starting at logon

The installer registers a per-user scheduled task (via the Task Scheduler COM API or `schtasks /Create /XML`):

| Setting | Value |
| --- | --- |
| Name | `CloudVault\Core (<user>)` |
| Trigger | At log on of the current user, delay 10 s |
| Action | `%LOCALAPPDATA%\Programs\CloudVault\CloudVault.Core.exe --background` |
| Run level | Least privilege (never “highest”) |
| Battery | Start on battery; do not stop on battery |
| Time limit | None |
| If already running | Do not start a new instance |
| On failure | Restart every 1 minute, up to 999 times |

- Core starts Tray (`CloudVault.Tray.exe`) after mounting, unless it is already running.
- **Mutual watchdog:** Tray checks Core’s pipe every 10 s and relaunches Core if it is gone (and the user did not choose Exit). Core relaunches Tray if Tray crashed (non-zero exit), at most 3 times per hour.
- A Settings toggle “Start CloudVault when I sign in” enables/disables the task.

### 21.2 Installer (WiX Toolset v5, Burn bundle)

1. Check Windows 10 22H2+ or Windows 11, x64.
2. If WinFsp ≥ 2.0 is not installed, run the bundled official WinFsp MSI (needs one admin prompt). Install only its core component (no developer files).
3. Install CloudVault per-user to `%LOCALAPPDATA%\Programs\CloudVault\` (no admin).
4. Register the scheduled task, Start menu shortcut, and the toast notification app id.
5. Register the shell extension (Phase 6).
6. Launch Core.

**Uninstall:** Exit Core and Tray (unmount), remove task, shell extension and shortcuts. Ask “Also delete local data?” If staging holds unsent files, list them and default to keeping the data folder. Never uninstall WinFsp automatically (other apps may use it).

### 21.3 Updates

- Once a day, Tray checks the project’s GitHub Releases API for a newer version and shows “Update available” in the dashboard. Never auto-install.
- On “Install update”: download the bundle over HTTPS, verify its SHA-256 against the release’s published checksum file (and Authenticode signature if the owner signs builds), then run it. The installer stops Core, replaces files, restarts Core. The database migrates on start.
- Code signing is optional for personal use; without it Windows SmartScreen will warn on first install.

## 22. Security

Secrets are encrypted to the Windows user, only the user’s own CloudVault processes can control Core, and no network traffic leaves for anywhere but Google (and GitHub for update checks).

- **Tokens and OAuth client:** DPAPI `ProtectedData.Protect(..., DataProtectionScope.CurrentUser)` with per-item entropy. Never write them anywhere in plain text, including temp files and crash dumps (disable full-memory dumps; use mini dumps without heap).
- **No passwords, no cookies:** the app never sees a Google password and never reads browser data.
- **TLS:** default .NET certificate validation. Never add a custom `ServerCertificateCustomValidationCallback`.
- **Allowed hosts:** `oauth2.googleapis.com`, `accounts.google.com`, `www.googleapis.com`, `api.github.com`, `github.com`, `objects.githubusercontent.com`. Enforce in a `DelegatingHandler` that refuses any other host.
- **Pipe:** current-user-only ACL + client exe path check (section 19).
- **Loopback OAuth listener:** bind to `127.0.0.1` only, random port, accept exactly one request with the matching `state`, close within 5 minutes.
- **Filesystem ACL:** the mount’s security descriptor grants access to the current user, SYSTEM and Administrators only (section 12.3). Other users on the PC cannot read Z:.
- **Local data folder:** set an ACL on `%LOCALAPPDATA%\CloudVault` granting only the current user and SYSTEM.
- **Destructive actions:** permanent delete only through the confirmation-token flow (section 19.3).
- **Dependencies:** pin package versions; enable NuGet package signature verification and `dotnet list package --vulnerable` in CI.
- **Logs:** a Serilog enricher/destructuring policy redacts any property named `*token*`, `*secret*`, `authorization`, `code`, and any value starting with `ya29.` or `1//`. A unit test feeds fake tokens through every log path and asserts none appear in output.

## 23. Logging and diagnostics

Logs must let someone find out why a file did or did not sync, without containing secrets or file contents.

- Serilog, files `logs\core-<date>.log` and `logs\tray-<date>.log`, rolling daily, keep 14 days, max 50 MB per file.
- Levels: `Information` by default; `Debug` switchable at runtime from Settings (for 1 hour, then back).
- Every line carries: timestamp (UTC, ms), level, component, `accountId` (short), `opId` or `itemId` where relevant, correlation id for Drive calls.
- Log each Drive call at `Debug`: method, path without query secrets, status, duration, bytes, retry number. Log every failure at `Warning` with Google’s `reason` field.
- Log every queued op state change at `Information`: `op 1532 UPLOAD_NEW \alex\Videos\trip.mp4 RUNNING → DONE 2.1 GB 3m12s`.
- File names appear in logs (needed for support); file contents never.
- **Counters** (exposed in diagnostics and the dashboard’s hidden “Stats” panel): API calls per minute per account, rate-limit hits, cache hit ratio, bytes down/up today, open handles, queue length, average read latency for cached and uncached reads.
- **Export diagnostics:** zip of last 3 days’ logs, redacted `config.json`, schema version, account states (no emails unless the user ticks a box), queue summary, counters.
- Unhandled exceptions in Core: log, write a mini dump to `logs\crash\`, exit with code 1 so the watchdog restarts it.

## 24. Configuration defaults

All tunables live in `%LOCALAPPDATA%\CloudVault\config.json`, validated on load (invalid values fall back to the default and log a warning). The Settings page edits the same keys.

```json
{
  "mount":   { "driveLetter": "Z:", "fallbackLetters": ["Y:", "X:", "W:"], "volumeLabel": "CloudVault" },
  "tray":    { "leftClick": "togglePause", "startAtLogon": true },
  "sync":    { "pollSeconds": 45, "pollAfterOwnOpSeconds": 3, "quotaRefreshMinutes": 10, "pause": { "blocksReads": false } },
  "api":     { "requestsPerSecond": 8, "burst": 10, "metadataConcurrency": 4, "downloadStreamsPerAccount": 8, "uploadConcurrency": 2, "maxBackoffSeconds": 64 },
  "cache":   { "directory": "%LOCALAPPDATA%\\CloudVault\\cache", "maxSizeGb": 100, "minFreeDiskGb": 30, "maxAgeDays": 0,
               "blockSizeKb": 1024, "readAheadMb": 32, "initialChunkMb": 16, "maxChunkMb": 256, "streamsPerFile": 4, "smallFileMb": 8 },
  "upload":  { "chunkMb": 64, "debounceSeconds": 5, "openFileSnapshotMinutes": 10, "dailyBudgetGb": 740,
               "tempPatterns": ["~$*", "~*.tmp", "*.tmp", ".~lock.*#", "*.swp", "*.swx", "*.crdownload", "*.part", "*.partial", "*.!ut"],
               "neverCreate": ["Thumbs.db", "desktop.ini", "ehthumbs.db"] },
  "safeSave": { "holdWindowSeconds": 10, "orphanTempSeconds": 60 },
  "moveGuard": { "windowSeconds": 120 },
  "bandwidth": { "uploadKBps": 0, "downloadKBps": 0, "backgroundDownloadKBps": 0 },
  "attributes": { "markUncachedOffline": true, "useRecallOnDataAccess": false },
  "logging": { "level": "Information", "retainDays": 14 },
  "updates": { "checkDaily": true }
}
```

`0` for bandwidth means unlimited. `backgroundDownloadKBps` applies to pin downloads and read-ahead only, never to reads an app is waiting on.

## 25. Phased build plan with acceptance criteria

Ten phases, each ending in checks that a person can run. A phase is complete only when every check passes on a real Windows 11 machine with a real test Google account (not the owner’s main accounts until Phase 4).

### Phase 0 — Spikes (prove the risky parts)

Build throwaway prototypes in `spikes/`, not in `src/`. Write results with numbers into `docs/SPIKES.md`.

1. WinFsp .NET “hello” filesystem: in-memory tree of 10,000 fake files mounted as `Z:` in network-drive mode. Compare `winfsp.net` (official) with `WinFsp.Native`: listing time, read throughput, stability over 1 hour. Pick one; default is official unless Native is clearly better and stable.
2. Offline attribute test: a folder of 200 fake `.mp4`/`.jpg` files, Explorer in “Large icons”. Count `Read` calls with and without `FILE_ATTRIBUTE_OFFLINE` (and with `RECALL_ON_DATA_ACCESS`). Record which stops thumbnail reads.
3. OAuth: desktop client, PKCE, loopback; connect 4 accounts; confirm refresh tokens survive 8 days (project In production).
4. Drive range reads: 1 GB file, measure throughput with 1, 2, 4 parallel range streams and chunk sizes 16/64/256 MiB.
5. Baseline: `rclone mount` of the same account with `--vfs-cache-mode full`. Record folder listing time cold/after-reboot and sequential read speed. This is the number CloudVault must beat or match.

**Exit:** `SPIKES.md` complete; binding chosen; attribute decision recorded in `DECISIONS_LOG.md`.

### Phase 1 — One account, read-only

Account add (section 8), DriveGateway (9), schema (7), crawl (10.1), NameMapper (11), filesystem read-only (12, writes return `STATUS_MEDIA_WRITE_PROTECTED`), basic block cache (13.1–13.2, single stream).

- [ ] A 100,000-item test account crawls completely; item count equals a reference count from `files.list`.
- [ ] After a reboot with the network unplugged, any already-crawled folder lists in under 300 ms.
- [ ] Names with `: ? * " < > |`, trailing dots, duplicates and `CON.txt` all appear, open, and show correct content.
- [ ] A 10 GB video plays in VLC within 3 s of opening, and the cache file’s on-disk size is far below 10 GB after watching 1 minute.
- [ ] Google Docs appear as `.gdoc` shortcuts and open in the browser.
- [ ] NameMapper unit tests (including 100,000-case round trip) pass.

### Phase 2 — Streaming and cache complete

Multi-stream fetcher, chunk growth, read-ahead, MD5 verification, eviction, offline behaviour (13, 17.3).

- [ ] Seeking anywhere in a 15 GB MKV in VLC responds within 2 s on a 100 Mbit line.
- [ ] Sequential copy of a 5 GB file from Z: to a local SSD reaches at least 80% of the rclone baseline.
- [ ] Cache stays under `maxSizeGb`; evicted files read correctly again.
- [ ] Network unplugged: cached files open; uncached files fail fast with “device not ready”; nothing freezes Explorer.
- [ ] A corrupted cache block (test hook flips bytes) is detected by MD5 and refetched.

### Phase 3 — Writes and the queue (one account)

Staging, operation queue, resumable uploads, folder create, rename, move, trash, safe-save detector, temp files, crash recovery (14, 15, 16.1).

- [ ] Copying 1,000 mixed files (1 KB–2 GB) into Z: results in identical files on Drive (MD5 match for all).
- [ ] Killing Core (`taskkill /f`) in the middle of a 4 GB upload, then restarting, resumes from the stored offset (log shows resumed offset > 0) and finishes with matching MD5.
- [ ] Saving a `.docx` 10 times in Word keeps one Drive file ID and creates 10 revisions; no `~WRL*.tmp` or `~$` files ever appear on Drive.
- [ ] Each pattern in section 14.2’s table passes its compat test.
- [ ] Deleting a folder of 5,000 files produces one Drive `TRASH` call (coalescing), and the folder is in Drive Trash.
- [ ] Unplugging the network during uploads loses nothing; uploads resume when it returns.
- [ ] Pull the power (or hard-reset a VM) during heavy writes: after boot, every written file is either uploaded or in the queue or in Recovered files.

### Phase 4 — Multiple accounts

Account roots, labels, isolation, quotas, upload budget, cross-account move guard, per-account free-space check (8, 12.2, 16.2, 18).

- [ ] 4 accounts connected; each folder shows only its account’s files; `Z:` properties show the combined total.
- [ ] Revoking one account’s access at myaccount.google.com puts only that account in `AUTH_REQUIRED`; the other three keep syncing.
- [ ] Copying a file larger than an account’s free space into it fails immediately with a “not enough space” dialog.
- [ ] Dragging a 3 GB file from account A’s folder to B’s: B gets it with matching MD5; A’s copy is trashed only after B’s upload finishes.
- [ ] Simulated budget exhaustion (test hook sets ledger to 739 GB) puts the next large upload in `WAIT_BUDGET` with a correct resume time.

### Phase 5 — Change tracking and conflicts

Change poller, change processor, Explorer notifications, conflict handling, full reconcile (10.2–10.3, 16.3).

- [ ] Files created, renamed, moved and trashed on drive.google.com show up correctly in an open Explorer window within 60 s, with no F5.
- [ ] Editing the same file on the web and locally before upload produces a conflict copy with both contents intact.
- [ ] Forcing an invalid page token triggers a full reconcile that ends with the index equal to a fresh crawl.
- [ ] Core idle for 1 hour with no changes makes about 80 `changes.list` calls per account per hour and no other calls besides quota refresh.

### Phase 6 — Pinning and Explorer menu

Pins, pin downloads, shell extension (17.1–17.2).

- [ ] Right-click → “Always keep on this PC” on a 20 GB folder downloads it fully; files lose the offline attribute; they open with the network unplugged.
- [ ] Filling the cache beyond its limit never evicts a pinned or dirty file.
- [ ] A file added on the web into a pinned folder is downloaded automatically within 2 minutes.

### Phase 7 — Tray, dashboard, IPC

All of sections 19 and 20.

- [ ] One left-click on the tray icon pauses all sync (uploads stop within one chunk, polling stops); another click resumes.
- [ ] Closing the dashboard or killing Tray leaves `Z:` working and syncing.
- [ ] Dashboard numbers for each account match drive.google.com’s storage page within 1%.
- [ ] A program running as another Windows user cannot connect to the pipe; an unknown exe as the same user is rejected.

### Phase 8 — Installer, startup and updates

Section 21.

- [ ] Fresh Windows 11 VM: one installer run, one admin prompt (WinFsp), then `Z:` appears; after reboot it appears again within 15 s of logon with no user action.
- [ ] Killing Core: it is back within 1 minute (watchdog or task restart).
- [ ] Uninstall removes the task, menu and app; with unsent files present, the data folder is kept by default.

### Phase 9 — Hardening

- [ ] Fault-injection suite (section 26.3) passes.
- [ ] 72-hour soak: continuous random reads/writes/renames across 4 accounts with network flaps every 30 min. Zero data loss, zero duplicate Drive files, Core memory stable (no growth over 10%).
- [ ] Performance targets met: idle CPU under 1%; Core memory under 250 MB with 1,000,000 indexed items; mount within 3 s of Core start; 5,000-item folder lists in under 300 ms.

## 26. Test plan

Three layers: fast unit tests with no I/O, integration tests against a real test Google account, and compatibility/fault tests against a mounted `Z:`. CI runs unit tests on every commit; the other two run before closing each phase.

### 26.1 Unit tests (`CloudVault.Domain.Tests`, must run in under 30 s)

| Area | Must cover |
| --- | --- |
| NameMapper | Every row of section 11.1; reserved names; long names; duplicates; suffix stability when the original is deleted; 100,000-case random round trip |
| SafeSaveDetector | Each pattern of section 14.2, plus: window expiry, two saves overlapping, rename-away then delete with no new file, temp file surviving 60 s |
| Queue coalescer | Every rule in section 15.3; ordering per item; dependency on a not-yet-created parent |
| Block map | Set/test across 4 GiB chunk boundaries; ranges spanning blocks; persistence round trip |
| ChangeProcessor | New/renamed/moved/trashed/removed; parent arriving after child; echo of own write skipped; moved outside My Drive; revision change with dirty local file → conflict |
| UploadBudget | Rolling window, the under-1-GB exception, resume-time calculation |
| Retry policy | Each status/reason row of section 9’s table maps to the right action |
| Log redaction | Fake tokens never appear in any sink |

Use an in-memory fake `IDriveGateway` (`FakeDrive`) that models files, revisions, changes and failure injection. All higher-level tests use it.

### 26.2 Integration tests (`CloudVault.Integration.Tests`, opt-in with `CV_TEST_ACCOUNT=1`)

Run against a dedicated test Google account whose token is provided by an environment variable. Each test creates its own folder `cv-test-<guid>` and trashes it afterwards. Cover: crawl of a seeded tree, change polling of web-made changes (made via the API from a second client), resumable upload resume, range reads, idempotent create adoption, quota fields.

### 26.3 Compatibility and fault tests (`CloudVault.FsCompat.Tests`, against mounted Z:)

Scripted with PowerShell and small helper exes:

- **Apps:** Explorer copy/move/rename/delete (via shell COM `IFileOperation`), Word and Excel save cycles (via COM automation), Notepad, Notepad++, Paint, Photoshop-style atomic replace (`MoveFileEx`), VLC and MPV seeking, 7-Zip opening a 10 GB archive and extracting one file, `robocopy /MIR` into Z:, Git clone into Z: (expect slow but correct), Chrome download saved directly to Z:.
- **Faults** (injected by a test hook in `DriveGateway` and by OS actions): network down for 10 s/10 min; DNS failure; 429 storms; 500s on every 5th call; upload session expired (410); token revoked; disk full on the cache drive; disk full on the account (403 `storageQuotaExceeded`); `taskkill /f` Core during each op type; VM hard reset during writes; database file deleted while stopped; database corrupted (random bytes) while stopped.
- **Pass rule for faults:** after recovery, a checker compares every local file written in the test with Drive by MD5. Any missing, duplicated, or mismatched file is a failure.

## 27. Pitfalls checklist and known limitations

Agents MUST re-read this list before closing each phase. Each item is a mistake that is easy to make and costly to find later.

### 27.1 Pitfalls (do not do these)

- [ ] Calling Google from inside a WinFsp metadata callback (`Open`, `GetFileInfo`, `ReadDirectory`). Explorer freezes. Metadata is SQLite only.
- [ ] Using `AutomaticDecompression` on media downloads, which breaks Range offsets.
- [ ] Storing the changes page token before the changes are committed, which silently loses changes after a crash.
- [ ] Getting the start page token after the crawl instead of before, which loses changes made during the crawl.
- [ ] Uploading each save as a new file instead of using the safe-save transfer, which loses version history and share links.
- [ ] Letting `Rename` across account folders succeed, which would create an item in B with A’s Drive ID.
- [ ] Assuming Drive names are unique or case-insensitive.
- [ ] Using Drive’s `files.delete` anywhere except Delete forever.
- [ ] Evicting a cache file that an open handle is reading, or any staging file.
- [ ] Setting a block bit before the bytes are written to the cache file.
- [ ] Retrying `invalid_grant` refreshes in a loop.
- [ ] Leaving the OAuth project in Testing mode (tokens die after 7 days).
- [ ] Linking a billing account to the Cloud project.
- [ ] Logging a URL that contains an access token, or a request’s `Authorization` header.
- [ ] Blocking the UI thread in Tray on a pipe call.
- [ ] Reporting a single account’s free space as the volume free space, or a pooled quota as if it were one account.
- [ ] Auto-placing files into whichever account has space. Forbidden (ADR-01).

### 27.2 Known limitations (document them in the README)

- Free space shown on `Z:` is the sum of all accounts; each account folder can hold only its own account’s free space.
- Uploads per account are limited by Google to about 750 GB per day, so bulk loading several TB takes several days.
- Google Docs, Sheets and Slides open in the browser; they cannot be edited as local files.
- Shared drives and “Shared with me” are not shown in v1.
- Windows file locking across devices is not possible: if a file is edited on two PCs at once, the result is a conflict copy, not a lock.
- Apps that read every byte of every file (some antivirus scans, backup tools, media library scanners) will download everything they touch. Exclude `Z:` from such tools or point them only at pinned folders. Test whether Windows Defender’s on-access scan reads whole files on this network drive during Phase 2 and record the result.
- Running programs or Git repositories from `Z:` works but is slow; it is meant for documents and media.
- The very first crawl of a large account takes minutes; the drive is usable during it, filling in as it goes.
