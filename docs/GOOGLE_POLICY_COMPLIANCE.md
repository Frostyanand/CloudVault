# Google API policy compliance

CloudVault is a **local Windows program**. This page says exactly what it does with Google data and how that lines up with Google's rules. It describes the code in this repository; it is not a claim of Google approval.

## What CloudVault is, in policy terms

- A desktop app that uses the **Google Drive API v3** on behalf of the signed-in user, to show and sync that user's own Drive files as a Windows drive.
- **There is no CloudVault server.** The author runs no backend, no analytics, no telemetry and no crash-upload service. Google data moves only between your PC and Google.
- **Two ways to sign in.** Official releases include CloudVault's shared Google sign-in (an OAuth client ID owned by the author; Google treats desktop-app client secrets as non-confidential). You can instead create your own Google Cloud OAuth client ([SETUP_GOOGLE.md](SETUP_GOOGLE.md)) and import it. Either way, tokens stay on your PC and the author never receives them. Each account remembers which client signed it in.

## Scope requested

| Scope | Why it is needed |
|---|---|
| `https://www.googleapis.com/auth/drive` | The app presents a full Drive as a drive letter: it must list, read, create, rename, move and trash any file the user chooses to browse, including files not created by the app. Narrower scopes (`drive.file`, `drive.appdata`) cannot see existing files, so they cannot do this job. |

This is a **restricted scope**. See "Verification status" below.

## Google API Services User Data Policy, including Limited Use

| Requirement | How CloudVault meets it |
|---|---|
| Use data only to provide the user-facing feature | Drive data is used only to present, read and write the user's files in Explorer. |
| No transfer to others | Data is never sent anywhere except Google's own APIs. No third-party services, no analytics SDKs. |
| No advertising / no selling | None. |
| No human reading of user data | The author never receives any. Logs stay on your PC, and diagnostics export is a manual action that you send yourself. |
| No use for AI/ML model training | None. |
| Secure storage | Refresh tokens are encrypted with Windows **DPAPI** (current-user scope). The OAuth client secret is stored encrypted the same way. Secrets and tokens are redacted from logs (`SecretRedactor`, covered by tests). |
| Secure transport | HTTPS only, through the official Google client library. Sign-in uses the OAuth 2.0 **loopback + PKCE** flow in the system browser; the app never sees a Google password. |
| Minimum data | Metadata is indexed locally in SQLite on your PC to make folders list instantly. File contents are cached locally only as you read them or pin them, in a folder you choose. |
| User control | Remove an account in the app to delete its tokens and local index. You can also revoke access at <https://myaccount.google.com/permissions>. |

## Drive API Terms and developer rules

- Every call goes through one gateway with rate limiting, back-off and retry, so the app does not hammer the API.
- **Deletion is safe by design:** removing a file moves it to Drive's **Trash**. `files.delete` and `emptyTrash` are never called, except by the explicit, confirmed "Delete permanently" button on the dashboard's Trash page.
- The app does not circumvent quotas or limits. It respects the roughly 750 GB/day upload limit with a configurable daily budget and bandwidth limits.
- It does not use accounts it was not signed in to, and never creates accounts.
- Google trademarks are not used to imply endorsement. CloudVault is not affiliated with or endorsed by Google.

## Verification status (be honest about it)

- The restricted `drive` scope means that an OAuth client used by the **general public** needs Google's OAuth app verification and an annual third-party security assessment (CASA). **This project has not been through that and does not claim to be verified or approved by Google.**
- While unverified, the shared sign-in is published but unverified: Google shows an "unverified app" screen and allows at most **100 people in total, for the life of the project**. When that is used up, CloudVault tells the user the shared sign-in may be full and points them to the own-client path. Using your own client (Testing mode, up to 100 test users you add yourself) has no such shared limit.
- Note that in *Testing* mode Google expires refresh tokens after 7 days, so you will have to sign in again weekly unless you publish your own client to Production (still unverified, with the usual warning screen and a 100-user cap).
- Never link a billing account to the Cloud project; the Drive API is free to use at its quotas.
- The privacy policy page is in [site/privacy/index.html](../site/privacy/index.html).

## Reporting issues

If you find the app behaving contrary to anything on this page, please open an issue on GitHub.
