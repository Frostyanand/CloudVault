using System.Net;

namespace CloudVault.Core.Google;

public enum FaultMode { None, Offline, RateLimit, ServerErrorEvery5, SessionExpired, Revoked, AccountFull }

/// <summary>
/// Test hook (spec 26.3). Only active when Core runs with --dev: the text in a mode file ("offline", "429", "500x5", "none") decides whether
/// each outgoing request fails. Lets fault tests run on the real drive without touching the PC's network.
/// </summary>
public sealed class FaultInjector(string modeFile, Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private FaultMode _mode; private DateTimeOffset _read = DateTimeOffset.MinValue; private int _count;
    public static FaultInjector? Active { get; set; }
    public int Injected { get; private set; }

    public static FaultMode Parse(string? text) => (text ?? "").Trim().ToLowerInvariant() switch
    {
        "offline" => FaultMode.Offline, "429" or "ratelimit" => FaultMode.RateLimit, "500x5" => FaultMode.ServerErrorEvery5, "410" => FaultMode.SessionExpired, "revoked" => FaultMode.Revoked, "full" => FaultMode.AccountFull, _ => FaultMode.None,
    };

    private FaultMode Mode()
    {
        var now = _clock();
        if (now - _read > TimeSpan.FromSeconds(1))
        {
            _read = now;
            try { _mode = File.Exists(modeFile) ? Parse(File.ReadAllText(modeFile)) : FaultMode.None; } catch (IOException) { }
        }
        return _mode;
    }

    /// <summary>Returns a fake response, or throws, when the current mode says this request must fail; null lets it through.</summary>
    public HttpResponseMessage? Intercept(HttpRequestMessage request)
    {
        var mode = Mode();
        if (mode == FaultMode.None) return null;
        switch (mode)
        {
            case FaultMode.Offline: Injected++; throw new HttpRequestException("fault injection: network is down");
            case FaultMode.RateLimit: Injected++; return Json(429, """{"error":{"code":429,"message":"Rate Limit Exceeded","errors":[{"reason":"rateLimitExceeded","message":"Rate Limit Exceeded"}]}}""", retryAfter: 1);
            case FaultMode.ServerErrorEvery5 when Interlocked.Increment(ref _count) % 5 == 0: Injected++; return Json(500, """{"error":{"code":500,"message":"Backend Error","errors":[{"reason":"backendError","message":"Backend Error"}]}}""");
            case FaultMode.Revoked when request.RequestUri!.Host.Equals("oauth2.googleapis.com", StringComparison.OrdinalIgnoreCase):
                Injected++; return Json(400, """{"error":"invalid_grant","error_description":"Token has been expired or revoked."}""");
            case FaultMode.Revoked when request.RequestUri!.Host.EndsWith("googleapis.com", StringComparison.OrdinalIgnoreCase):
                Injected++; return Json(401, """{"error":{"code":401,"message":"Invalid Credentials","errors":[{"reason":"authError","message":"Invalid Credentials"}]}}""");
            case FaultMode.AccountFull when request.RequestUri!.Query.Contains("uploadType=resumable", StringComparison.OrdinalIgnoreCase) && request.Method != HttpMethod.Put:
                Injected++; return Json(403, """{"error":{"code":403,"message":"The user's Drive storage quota has been exceeded.","errors":[{"reason":"storageQuotaExceeded","message":"The user's Drive storage quota has been exceeded."}]}}""");
            case FaultMode.SessionExpired when request.Method == HttpMethod.Put && request.RequestUri!.Query.Contains("upload_id", StringComparison.OrdinalIgnoreCase): Injected++; return Json(410, """{"error":{"code":410,"message":"Gone"}}""");
        }
        return null;
    }

    private static HttpResponseMessage Json(int status, string body, int? retryAfter = null)
    {
        var r = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        if (retryAfter is { } s) r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(s));
        return r;
    }
}
