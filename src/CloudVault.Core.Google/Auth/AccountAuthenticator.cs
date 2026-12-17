using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Requests;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Util.Store;

namespace CloudVault.Core.Google.Auth;

/// <summary>Loopback + PKCE OAuth for one account (spec 5, 8). Never logs tokens or codes.</summary>
public sealed class AccountAuthenticator(ClientSecrets client)
{
    public const string DriveScope = "https://www.googleapis.com/auth/drive";
    public static readonly TimeSpan ConsentTimeout = TimeSpan.FromMinutes(5);

    private sealed class Flow : GoogleAuthorizationCodeFlow
    {
        private readonly string? _hint;
        public Flow(Initializer i, string? loginHint) : base(i) => _hint = loginHint;
        public override AuthorizationCodeRequestUrl CreateAuthorizationCodeRequest(string redirectUri)
        {
            var r = (GoogleAuthorizationCodeRequestUrl)base.CreateAuthorizationCodeRequest(redirectUri);
            r.AccessType = "offline";
            r.Prompt = _hint is null ? "consent select_account" : "consent";
            r.LoginHint = _hint;
            return r;
        }
    }

    private GoogleAuthorizationCodeFlow MakeFlow(IDataStore store, string? hint) => new Flow(new GoogleAuthorizationCodeFlow.Initializer
    {
        ClientSecrets = client,
        Scopes = [DriveScope],
        DataStore = store,
    }, hint);

    /// <summary>Opens the browser, waits at most 5 minutes, returns a credential whose refresh token is stored in <paramref name="store"/>.</summary>
    public async Task<UserCredential> AuthorizeAsync(string accountId, IDataStore store, string? loginHint, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ConsentTimeout);
        var receiver = new LocalServerCodeReceiver(
            "<html><body style=\"font-family:sans-serif\"><h2>CloudVault connected.</h2><p>You can close this tab.</p></body></html>",
            LocalServerCodeReceiver.CallbackUriChooserStrategy.Default);
        var app = new AuthorizationCodeInstalledApp(MakeFlow(store, loginHint), receiver);
        return await app.AuthorizeAsync(accountId, cts.Token).ConfigureAwait(false);
    }

    /// <summary>Credential from a previously stored token. No network. Null when nothing is stored.</summary>
    public async Task<UserCredential?> LoadAsync(string accountId, IDataStore store, CancellationToken ct)
    {
        var flow = MakeFlow(store, null);
        var token = await flow.LoadTokenAsync(accountId, ct).ConfigureAwait(false);
        return token is null ? null : new UserCredential(flow, accountId, token);
    }

    /// <summary>Revokes the refresh token at Google (account disconnect).</summary>
    public static async Task RevokeAsync(UserCredential cred, CancellationToken ct)
    {
        try { await cred.RevokeTokenAsync(ct).ConfigureAwait(false); } catch { /* best effort */ }
    }

    public static ClientSecrets ParseClientJson(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        var section = root.TryGetProperty("installed", out var i) ? i : throw new InvalidDataException("Not a Desktop app OAuth client file (no 'installed' section).");
        return new ClientSecrets { ClientId = section.GetProperty("client_id").GetString()!, ClientSecret = section.GetProperty("client_secret").GetString()! };
    }
}
