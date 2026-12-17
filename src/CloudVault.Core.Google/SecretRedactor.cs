using System.Text.RegularExpressions;

namespace CloudVault.Core.Google;

/// <summary>Spec 22: removes tokens, secrets and auth codes from any text before it can reach a log.</summary>
public static partial class SecretRedactor
{
    public const string Mask = "[REDACTED]";

    [GeneratedRegex(@"ya29\.[A-Za-z0-9_\-\.]+")] private static partial Regex AccessToken();
    [GeneratedRegex(@"1//[A-Za-z0-9_\-\.]+")] private static partial Regex RefreshToken();
    [GeneratedRegex(@"(?i)(bearer|basic)\s+[A-Za-z0-9_\-\.=+/]+")] private static partial Regex AuthHeader();
    [GeneratedRegex(@"(?i)([?&""'\s]?)(access_token|refresh_token|client_secret|code|code_verifier|id_token|authorization)(=|""?\s*:\s*""?)[^&""'\s,}]+")] private static partial Regex KeyValue();

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        text = AccessToken().Replace(text, Mask);
        text = RefreshToken().Replace(text, Mask);
        text = AuthHeader().Replace(text, m => m.Groups[1].Value + " " + Mask);
        text = KeyValue().Replace(text, m => m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value + Mask);
        return text;
    }

    public static bool IsSensitiveKey(string name) =>
        name.Contains("token", StringComparison.OrdinalIgnoreCase) || name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("authorization", StringComparison.OrdinalIgnoreCase) || name.Equals("code", StringComparison.OrdinalIgnoreCase);
}
