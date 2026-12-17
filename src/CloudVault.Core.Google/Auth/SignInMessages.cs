using System.Security.Cryptography;

namespace CloudVault.Core.Google.Auth;

/// <summary>Turns a failed Google sign-in into a message the user can act on.</summary>
public static class SignInMessages
{
    public const string BuiltIn = "builtin";
    public const string Own = "own";

    public const string DemoFull =
        "CloudVault's shared Google sign-in may be full. While it is unverified, Google allows it to serve only 100 people in total, and after that it stops "
        + "working for new people (Google shows \"Sign-in with Google temporarily disabled\" or an access-denied error). "
        + "Use your own Google OAuth client instead: on the Accounts page choose \"Import my own OAuth client\", then \"Add account with my own client\". "
        + "The steps are in docs/SETUP_GOOGLE.md.";

    /// <summary>
    /// Google does not publish an exact error for the 100-user limit: the person usually stays on a Google page that says sign-in is
    /// disabled, so CloudVault only sees a timeout. Because of that, a timeout or an access-denied answer on the shared sign-in
    /// is reported as "may be full", which is also the honest answer.
    /// </summary>
    public static string For(Exception e, string client, Func<string, string> redact)
    {
        var text = FullText(e).ToLowerInvariant();
        var builtIn = client == BuiltIn;
        var cancelled = e is OperationCanceledException || e.InnerException is OperationCanceledException;
        var denied = text.Contains("access_denied") || text.Contains("access denied");
        var limit = text.Contains("user cap") || text.Contains("user limit") || text.Contains("100 user") || text.Contains("temporarily disabled");

        if (builtIn && limit) return DemoFull;
        if (builtIn && denied) return "Google did not allow the sign-in. If you did not cancel it yourself, " + DemoFull;
        if (cancelled) return builtIn ? "The sign-in did not finish in 5 minutes, or was cancelled. If Google showed an error page instead of the sign-in, " + DemoFull : "Sign-in was cancelled or timed out.";
        return redact(e.Message);
    }

    private static string FullText(Exception e)
    {
        var parts = new List<string>();
        for (var x = e; x is not null; x = x.InnerException) parts.Add(x.GetType().Name + " " + x.Message);
        return string.Join(" | ", parts);
    }
}
