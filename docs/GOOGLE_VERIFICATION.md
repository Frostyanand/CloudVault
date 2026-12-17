# Publishing the OAuth app and applying for Google verification

This is the checklist for the owner of the Google Cloud project. It contains no secrets. Do not paste the client ID or client secret anywhere public.

## Where things stand

- Homepage and privacy policy are on your own domain (`site/` on Vercel). Both pages state the Limited Use commitment.
- The app asks for one scope: `https://www.googleapis.com/auth/drive`. Google classes it as **restricted**.

## 1. Prepare the consent screen (Google Auth platform)

| Field | Value |
|---|---|
| App name | CloudVault |
| User support email | an address you read |
| App logo | the CloudVault mark (square, under 1 MB) |
| Application home page | `https://<your-domain>/` |
| Privacy policy link | `https://<your-domain>/privacy` |
| Authorized domains | `<your-domain>` (verify ownership in Google Search Console first) |
| Developer contact | an address you read |
| Audience | External |

The home page link, the privacy link and the app name on the consent screen must match what visitors see on the site.

## 2. Data access: scope and justification

Add the scope `.../auth/drive`. Suggested justification (edit to taste):

> CloudVault presents a user's own Google Drive as a drive letter in Windows File Explorer. To list, open, create, rename, move and trash the files and folders the user already has, including ones not created by CloudVault, the app needs full Drive access. The narrower scopes (`drive.file`, `drive.appdata`) only expose files the app created itself, which cannot provide a drive letter. All data stays on the user's PC; CloudVault has no server. Deletes move files to Drive's Trash; permanent deletion happens only when the user confirms it.

## 3. Publish

Audience → **Publish app** (status "In production"). Until verification finishes:

- Users see "Google hasn't verified this app" and must choose Advanced → Go to CloudVault.
- At most **100 new users** can ever authorize the project (lifetime, not resettable).

## 4. Submit for verification

In the Verification Center, submit with:

1. **Demo video** (YouTube, unlisted, English). Show, in order:
   - the app name and the OAuth consent screen, with the client ID visible in the browser address bar;
   - granting access;
   - CloudVault using it: the drive appearing in Explorer, opening a folder, opening a file, saving a new file, deleting one to Drive's Trash;
   - the privacy policy page.
2. The scope justification above.
3. Proof of domain ownership (Search Console).

## 5. Security assessment (CASA)

Because `drive` is restricted, Google will ask for an annual third-party assessment (CASA) after the review starts. You pick an authorized assessor, they scan and review the app, and send Google a letter of validation. Fees and effort vary by assessor and tier; get quotes before committing. The project is open source and has no server, which keeps the scope of the assessment small.

## 6. After approval

- Remove the "unverified" warning text from the FAQ on the site and from `docs/GOOGLE_POLICY_COMPLIANCE.md`.
- Mention the 100-user cap no longer applies.
- Put the annual re-assessment date in your calendar.
