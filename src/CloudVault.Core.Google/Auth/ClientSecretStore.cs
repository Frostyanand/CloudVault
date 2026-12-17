using System.Security.Cryptography;
using System.Text;

namespace CloudVault.Core.Google.Auth;

/// <summary>The imported OAuth client JSON, DPAPI-encrypted at rest (spec 5, 22). Never stored or logged in plain text.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public static class ClientSecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("CloudVault.oauth_client");
    public const string FileName = "oauth_client.json";           // name from the spec; contents are an encrypted blob

    public static void Import(string dataDir, string clientJsonPath)
    {
        var json = File.ReadAllText(clientJsonPath);
        AccountAuthenticator.ParseClientJson(json);                // validates it is a Desktop-app client file
        Directory.CreateDirectory(dataDir);
        File.WriteAllBytes(Path.Combine(dataDir, FileName), ProtectedData.Protect(Encoding.UTF8.GetBytes(json), Entropy, DataProtectionScope.CurrentUser));
    }

    public static bool Exists(string dataDir) => File.Exists(Path.Combine(dataDir, FileName));

    public static global::Google.Apis.Auth.OAuth2.ClientSecrets Load(string dataDir)
    {
        var blob = File.ReadAllBytes(Path.Combine(dataDir, FileName));
        return AccountAuthenticator.ParseClientJson(Encoding.UTF8.GetString(ProtectedData.Unprotect(blob, Entropy, DataProtectionScope.CurrentUser)));
    }
}
