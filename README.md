# CloudVault

CloudVault mounts several Google Drive accounts as **one Windows drive letter**. Each account is its own folder on the drive. Folders list instantly (from a local index), files stream on demand and are cached, and changes sync both ways in the background. It lives in the system tray.

> **Status:** v1.0 for personal use. Windows 10 22H2 / Windows 11, x64 only. MIT licensed. Not affiliated with or endorsed by Google.

## Why

Free and paid Google accounts each come with their own storage. CloudVault lets you use several of them as one tidy drive in Explorer, with no sync-everything folder eating your disk: you only keep on this PC what you open or pin.

```
Y:\                      <- one drive letter (you choose the letter and the name)
 ├─ work\                <- Google account 1
 ├─ family\              <- Google account 2
 └─ archive\             <- Google account 3
```

## How it works

- **WinFsp** provides the virtual drive. A background service (`CloudVault.Core`) answers Explorer from a local **SQLite** index, so folders list instantly, and streams file data from Drive in ranges with a sparse on-disk cache.
- A **durable operation queue** performs every change on Drive (upload, rename, move, trash) with retries, resume and per-account rate limiting. Remote changes are picked up by polling the Drive change feed.
- A **WPF tray app** (left-click for a small status panel) provides the dashboard: accounts, queue, conflicts, cache, limits, trash and settings (drive name and letter, cache location and size).
- Tokens are encrypted with Windows DPAPI. There is no CloudVault server of any kind.

## What it does

- Several Google accounts under one drive, e.g. `Y:\work`, `Y:\family`. Nothing is ever placed in an account you did not choose.
- Opens big files at once and downloads only the parts an app reads (video seeking works). Cache size and location are yours to choose.
- Writes are queued and uploaded safely, including Word/Excel "safe save" patterns. Interrupted uploads resume; a crash never loses an unsent file.
- "Always keep on this PC" (right-click, then *Show more options* on Windows 11) keeps a folder fully offline.
- Moves folders between accounts safely: copy, verify checksum, upload, and only then move the original to Drive's Trash.
- Deletes go to **Drive's Trash**. Permanent delete exists only on the dashboard's Trash page and asks for confirmation.
- Pause, bandwidth limits, daily upload budget, conflict resolution, update check and diagnostics from the dashboard.

## Privacy and Google policy compliance

CloudVault talks only to Google (and, once a day, GitHub to look for a new release, which you can turn off). It has no server, telemetry or analytics, and the author never sees your data. It follows the Google API Services User Data Policy, including the Limited Use requirements, and uses Drive's Trash instead of permanent deletion. You use **your own** OAuth client; none is bundled.

CloudVault needs the restricted `drive` scope and is **not yet verified by Google**. Official releases include a shared "Continue with Google" sign-in, which Google limits to **100 people in total** until it is verified. If it is full, you can create your own Google Cloud OAuth client and use that instead. The full, honest write-up is in [docs/GOOGLE_POLICY_COMPLIANCE.md](docs/GOOGLE_POLICY_COMPLIANCE.md); the privacy policy is in [site/privacy/index.html](site/privacy/index.html).

## Install

1. Download `CloudVault-Setup-1.0.0.exe` from the [Releases](https://github.com/Frostyanand/CloudVault/releases) page and check it against `SHA256SUMS.txt`. It installs [WinFsp](https://winfsp.dev) if missing (one admin prompt), then CloudVault itself (per-user).
2. CloudVault opens by itself. On the Accounts page choose **Continue with Google** and sign in (Google shows an "unverified app" screen: *Advanced*, then *Go to CloudVault*).
3. If the shared sign-in is full, create your own OAuth client ([docs/SETUP_GOOGLE.md](docs/SETUP_GOOGLE.md)), choose **Import my own OAuth client**, then **Add account with my own client**.

Using your own OAuth client is optional: the steps are in [docs/SETUP_GOOGLE.md](docs/SETUP_GOOGLE.md). **Never link a billing account to that Cloud project.**

## Build from source

```powershell
dotnet build                       # solution
dotnet test tests\CloudVault.Domain.Tests     # one test project at a time
.\scripts\Build-Installer.ps1      # publish + MSI (needs the WiX SDK from NuGet)
```

Requires the .NET 10 SDK and WinFsp. Opt-in live tests: see [docs/TESTING_VM.md](docs/TESTING_VM.md) (`CV_FSCOMPAT`, `scripts/test_crash_recovery.py`).

## Known limitations

- Free space shown on the drive is the sum of all accounts; one account folder can hold only that account's free space.
- Google limits uploads to about 750 GB per day per account, so loading several TB takes days.
- Google Docs, Sheets and Slides appear as small `.url` shortcuts that open in the browser; they are not editable as files.
- Shared drives and "Shared with me" are not shown.
- Editing the same file on two PCs at once produces a conflict copy, not a lock.
- Programs that read every byte of every file (virus scans, backup tools, media library scanners) will download everything they touch. Exclude the drive from them.
- Explorer image thumbnails download the whole image, even for files not cached yet (measured, see [docs/SPIKES.md](docs/SPIKES.md)). Turn thumbnails off for big photo folders if you want to avoid that.
- Running programs or Git repositories from the drive works but is slow; it is meant for documents and media.
- The drive reports its file system as "CloudVault", not NTFS. Hidden/read-only attribute changes are accepted but not stored.
- Windows 11 shows the right-click entries under *Show more options*.
- The first crawl of a large account takes minutes; the drive is usable while it fills in.

## What has been tested

About 390 automated tests, a 15-minute two-account soak with simulated network flaps, live cross-account moves, VLC playback and transcoding on the drive, and the installer (install, upgrade, repair, uninstall, logon task, crash restart) in a clean Windows 11 VM. Not tested: Microsoft Office itself (its save pattern is covered by scripted tests), the 72-hour soak, and a 1M-item index. Details and numbers are in [docs/SPIKES.md](docs/SPIKES.md) and [docs/DECISIONS_LOG.md](docs/DECISIONS_LOG.md).

## Safety rules the code follows

Never destroy data: only Drive's Trash is used (except the confirmed "Delete permanently" action). Unsent local changes are never evicted or deleted. Tokens are encrypted with Windows DPAPI and never logged. Every Google call goes through one gateway with rate limiting and retry. See [docs/DECISIONS_LOG.md](docs/DECISIONS_LOG.md) for every design decision.

## License

MIT, see [LICENSE](LICENSE). Third-party components: [docs/THIRD_PARTY_NOTICES.md](docs/THIRD_PARTY_NOTICES.md). WinFsp is a separate runtime dependency licensed under GPLv3 with a free/open-source software exception.

## UI tests

The dashboard is tested through Windows UI Automation: `set CV_UI=1` then `dotnet test tests\CloudVault.UiTests`. They start CloudVault, click through the real windows and restore your settings afterwards. Exit CloudVault first; they refuse to touch programs they did not start.
