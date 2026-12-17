using CloudVault.Core.Google.Auth;

namespace CloudVault.Core;

/// <summary>The Google sign-in identity (client ID) shipped inside official CloudVault releases, so people can simply "Continue with Google".</summary>
internal static class BuiltInOAuthClient
{
    public const string ResourceName = "cloudvault.builtin_oauth_client.json";

    public static global::Google.Apis.Auth.OAuth2.ClientSecrets? TryLoad()
    {
        try
        {
            using var s = typeof(BuiltInOAuthClient).Assembly.GetManifestResourceStream(ResourceName);
            if (s is null) return null;
            using var r = new StreamReader(s);
            return AccountAuthenticator.ParseClientJson(r.ReadToEnd());
        }
        catch (Exception) { return null; }
    }
}
