# Spike results

## S1 - WinFsp .NET "hello" mount (2026-12-17, partial)
- Official `winfsp.net` 2.2.26323 on WinFsp 2.2; mounted a SQLite-backed read-only demo (`CloudVault.Core --demo`).
- Mounted in **network-drive mode** (`Prefix=\cloudvault\vault`); letter auto-picked **Y:** because the owner's real `Z:` exists.
- 2,001-entry folder listed in ~200 ms from PowerShell cold (includes process overhead). Names mapped correctly (`：`, `？`, `CON＿.txt`, `(2)` duplicate). `.gsheet.url` content generated. Mid-file read bytes verified. Writes refused with "media is write protected". Clean unmount on process stop.
- Not done: 10,000-file / 1-hour stability run, comparison with `WinFsp.Native` (pre-release only: 0.1.x). Decision: stay on official `winfsp.net` (D-013).

## S2 Offline attribute / thumbnails, S3 OAuth 8-day tokens, S4 range throughput, S5 rclone baseline
Pending (need real accounts / Explorer observation).
