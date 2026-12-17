# Google Cloud setup (do this once, by hand, before Phase 1)

CloudVault never automates these steps.

1. console.cloud.google.com, signed in with any one of your accounts: create project `cloudvault-personal`.
2. APIs & Services > Library: enable **Google Drive API** only.
3. Google Auth Platform > Branding: app name `CloudVault`, support email = yours. No logo.
4. Audience: **External**, then **Publish app** so status is **In production** (Testing mode kills refresh tokens after 7 days).
5. Data access: add scope `https://www.googleapis.com/auth/drive`. Do not submit for verification.
6. Clients > Create client: type **Desktop app**, name `CloudVault Desktop`. Download the JSON.
7. Never link a billing account to this project.
8. In CloudVault first run, click **Import OAuth client** and pick the JSON.

When adding each account you will see "Google hasn't verified this app": Advanced > Go to CloudVault (unsafe) > allow. Once per account.
