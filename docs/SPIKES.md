# Spike results

## S1 - WinFsp .NET "hello" mount (2026-12-17, partial)
- Official `winfsp.net` 2.2.26323 on WinFsp 2.2; mounted a SQLite-backed read-only demo (`CloudVault.Core --demo`).
- Mounted in **network-drive mode** (`Prefix=\cloudvault\vault`); letter auto-picked **Y:** because the owner's real `Z:` exists.
- 2,001-entry folder listed in ~200 ms from PowerShell cold (includes process overhead). Names mapped correctly (`ï¼š`, `ï¼Ÿ`, `CONï¼¿.txt`, `(2)` duplicate). `.gsheet.url` content generated. Mid-file read bytes verified. Writes refused with "media is write protected". Clean unmount on process stop.
- Not done: 10,000-file / 1-hour stability run, comparison with `WinFsp.Native` (pre-release only: 0.1.x). Decision: stay on official `winfsp.net` (D-013).

## S2 - Offline attribute vs thumbnail reads (2026-12-17)
- Method: `scripts\spike_thumbs.ps1`. 40 fresh 640x480 noise JPEGs (10.8 MB) on a test account, evicted from the cache, then `IShellItemImageFactory.GetImage` (256 px) on each, which is the call Explorer's large-icon view makes. Bytes CloudVault downloaded were read from the cache stats.
- Results (all 40 calls returned an image in every mode):

| Attribute on uncached files | Downloaded for thumbnails | Time |
| --- | --- | --- |
| none (baseline) | 10,778 KB of 10,778 KB (100%) | 70 s |
| `FILE_ATTRIBUTE_OFFLINE` | 10,781 KB of 10,781 KB (100%) | 60 s |
| `FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS` | 10,781 KB of 10,781 KB (100%) | 107 s |

- Finding: through the shell thumbnail API **neither attribute stops thumbnail reads**; an image thumbnail pulls the whole file. Not tested: Explorer's own window (needs a person watching it). Decision D-035.

## S3 OAuth 8-day tokens, S5 rclone baseline
Pending: S3 needs the app in Production and 8 real days (the OAuth app is in Testing mode, where Google expires refresh tokens after 7 days; this is why Production publishing is on the roadmap). S5 needs an rclone download, which has not been approved.
