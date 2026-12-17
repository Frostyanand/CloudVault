# What you need to do (in order)

You can do these while the code is being built. Nothing here is urgent except A and B before Phase 1 testing.

## A. Google Cloud project (about 15 minutes, once)
1. Open https://console.cloud.google.com signed in as ONE of your four accounts.
2. Top bar > project picker > **New project**. Name `cloudvault-personal`. Create. Make sure it is selected.
3. Menu > **APIs & Services > Library**. Search "Google Drive API" > **Enable**. Enable nothing else.
4. Menu > **Google Auth Platform** (or "OAuth consent screen") > Get started:
   - App name `CloudVault`, support email = your email.
   - Audience: **External**. Contact email = yours. Accept terms. Create.
5. **Branding:** leave the logo empty.
6. **Audience** page: click **Publish app** and confirm. Status must say **In production** (not "Testing").
7. **Data access** page: **Add or remove scopes**, tick `.../auth/drive` (See, edit, create, and delete all of your Google Drive files). Save. Do NOT click "submit for verification".
8. **Clients** page > **Create client**: type **Desktop app**, name `CloudVault Desktop`. Create, then **Download JSON**.
9. Save the JSON to `C:\Vault 1\Frosty Coder\Projects\CloudVault\secrets\oauth_client.json` (the folder is git-ignored). Tell me when done.
10. Never open **Billing** for this project and never link a billing account.

## B. Windows installs on this PC
1. **WinFsp**: download the MSI from https://winfsp.dev/rel/ (latest 2.x), run it, keep the default "Core" feature; accept the admin prompt. Reboot if asked.
2. **Visual Studio Build Tools 2022/2026** with the ".NET desktop development" workload (needed for the WPF tray app and the Explorer menu later). Not urgent until Phase 6-7.
3. Pick the **cache drive**: a different drive with 150+ GB free, NTFS. Tell me the letter (you can also change it later in the app's Settings).

## C. Drive letter
Your existing drive `Z:` is safe. CloudVault checks every letter already in use (including disconnected mapped drives) and picks a free one automatically (it tries Y:, X:, W: ..., then any free letter), remembers it, and shows it in the tray. You can choose another letter in Settings.

## D. Test Google account
Create (or nominate) one **spare Google account** just for testing. Not one of your four. It needs no special storage; free 15 GB is enough. You will click through the "unverified app" screen once for it.

## E. VMware test VM (when I ask, around Phase 3)
1. Create a Windows 11 x64 VM (4 CPU, 8 GB RAM, 80 GB disk), local account with auto-logon.
2. Inside it install: VMware Tools, WinFsp MSI, .NET 10 SDK (`winget install Microsoft.DotNet.SDK.10`), VLC.
3. Snapshot it as `clean-base`.
4. Tell me the `.vmx` path; I will write `scripts/vm/vm.local.json` with you.

## F. Later (Phase 8)
A GitHub repo for the project (public, MIT) so the update checker has somewhere to look. Optional: a code-signing certificate (skip for personal use).

## What you do NOT need to do
Add your 4 accounts now, install WiX, or touch the database. The app's first-run screen walks you through adding accounts once the build is ready.


---
## Status update (2026-12-17) — what is still on your side

Done by the build so far and verified live on the spare test account: browsing, streaming, caching, uploads, offline pinning, bandwidth limits, tray and dashboard, crash recovery, network faults, revoked sign-in, account-full, installer packages.

### 1. Create the Windows 11 test VM (you, about 30 minutes, once)
Follow section E above, then copy `scripts\vm\vm.local.json.example` to `scripts\vm\vm.local.json` and fill in the `.vmx` path, snapshot name and the VM login. After that I can run the installer tests with one command: `scripts\vm\Run-InVm.ps1 -GuestScript scripts\vm\guest\Test-Installer.ps1`. Nothing in the VM touches your real PC.

### 2. Add a second spare Google account to the tray app (you, 3 minutes)
Needed to test "Move to account" and several-account behaviour live. Open CloudVault from the tray, Accounts, Add account, sign in with a second spare (not one of your four). Tell me when it is done.

### 3. Later, when everything above passes
- Delete the plain copy of the OAuth client file: `secrets\oauth_client.json` and the original on your Desktop (the app keeps an encrypted copy).
- Create the public GitHub repository (MIT) and give me the `owner/name`; I will set `updates.repository` and prepare the first release (the installer files plus a SHA256SUMS.txt).
- Fill in the homepage and privacy policy URLs in the Google consent screen and publish it to Production (see `docs/SETUP_GOOGLE.md`), then add your four real accounts from the tray.
