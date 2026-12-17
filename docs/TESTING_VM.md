# Automated testing with VMware

Goal: you do as little by hand as possible. A host script drives a Windows 11 guest through `vmrun`.

## One-time manual setup (you)
1. Create a Windows 11 x64 VM (4 CPU, 8 GB RAM, 80 GB disk). Sign in with a local account, enable auto-logon.
2. Install in the guest: VMware Tools, the WinFsp MSI, the .NET 10 SDK, VLC, Office (optional, for Word/Excel saves).
3. Take a snapshot named `clean-base` with the VM running and logged in.
4. Put the VM path and guest credentials in `scripts/vm/vm.local.json` (git-ignored):
   `{ "vmx": "D:\\VMs\\cv-test\\cv-test.vmx", "guestUser": "tester", "guestPassword": "..." }`

## What the scripts do (`scripts/vm/`)
- `Run-InVm.ps1 -Suite unit|fscompat|faults`: revert to `clean-base`, start the VM, copy the published build and `tests\` into `C:\cv\`, run the suite in the guest through `vmrun runProgramInGuest`, copy `results\` back to the host, power off.
- Fault tests use host-side `vmrun` actions: hard reset (`vmrun reset hard`) during writes, network flaps by toggling the VM's network adapter (`vmrun disconnectNetworkAdapter` is not available everywhere, so the guest script uses `Disable-NetAdapter`).
- The real-Google tests need a **dedicated test account** token passed as `CV_TEST_ACCOUNT=1` plus an env var holding its token. Never your main four accounts before Phase 4.

## What stays manual
- First OAuth consent click-through per account (browser, "unverified app" screen).
- Judging feel: VLC seek responsiveness, Explorer thumbnails. The scripts record timings; you eyeball the result.
- Word/Excel save cycles need the guest logged in with a desktop session (they run through COM automation there).

## Current scripts (what exists today)
- `scripts\Build-Installer.ps1` builds `installer\CloudVault.Installer\bin\x64\Release\CloudVault.msi` (publishes first).
- `scripts\vm\Run-InVm.ps1 -GuestScript .\scripts\vm\guest\Test-Installer.ps1` reverts the VM to the snapshot named in `vm.local.json`, copies the MSI and the guest script in, runs it in the logged-in session, copies `results.txt` back to `artifacts\vm-results\<time>\` and powers the VM off. Copy `scripts\vm\vm.local.json.example` to `vm.local.json` and fill it in.
- `Test-Installer.ps1` checks: WinFsp installs, per-user MSI install, files and Start-menu shortcut, logon task (least privilege), Core and Tray start, drive mounted within 15 s, Core returns within 60 s of being killed, upgrade in place, uninstall removes everything but user data.
- On the host (against the mounted drive): `CV_FSCOMPAT=<folder on the drive> dotnet test tests\CloudVault.FsCompat.Tests` (28 file-system behaviour tests) and `python scripts\test_crash_recovery.py <folder on the drive> [rounds]` (hard-kills Core during writes and checks every file against Drive).
