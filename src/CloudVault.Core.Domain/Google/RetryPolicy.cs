namespace CloudVault.Core.Domain.Google;

public enum RetryAction
{
    RefreshTokenThenRetryOnce, Backoff, BlockAccountFull, WaitBudget,
    NoRetryDownloadQuota, NoRetryAbusive, NoRetryMarkReadOnly, NoRetryPollChanges, NoRetryFail,
}

/// <summary>Maps a Drive response to an action (spec section 9 table).</summary>
public static class RetryPolicy
{
    public const long BudgetGuardBytes = 700L * 1000 * 1000 * 1000;

    public static RetryAction Classify(int status, string? reason, bool isUpload, long uploadedLast24h, bool isSecond401 = false)
    {
        if (status == 401) return isSecond401 ? RetryAction.NoRetryFail : RetryAction.RefreshTokenThenRetryOnce;
        if (status == 429) return RetryAction.Backoff;
        if (status == 403)
        {
            switch (reason)
            {
                case "storageQuotaExceeded": return RetryAction.BlockAccountFull;
                case "downloadQuotaExceeded": return RetryAction.NoRetryDownloadQuota;
                case "cannotDownloadAbusiveFile": return RetryAction.NoRetryAbusive;
                case "insufficientFilePermissions": return RetryAction.NoRetryMarkReadOnly;
                case "userRateLimitExceeded" or "rateLimitExceeded":
                    return isUpload && uploadedLast24h >= BudgetGuardBytes ? RetryAction.WaitBudget : RetryAction.Backoff;
            }
            return isUpload && uploadedLast24h >= BudgetGuardBytes ? RetryAction.WaitBudget : RetryAction.NoRetryFail;
        }
        if (status == 404) return RetryAction.NoRetryPollChanges;
        if (status is 500 or 502 or 503 or 504 or 0) return RetryAction.Backoff; // 0 = timeout/reset/DNS
        return RetryAction.NoRetryFail;
    }

    /// <summary>2^n seconds plus jitter (0..1 s), capped.</summary>
    public static TimeSpan Backoff(int attempt, double jitter01, int capSeconds = 64)
    {
        var s = Math.Min(Math.Pow(2, attempt), capSeconds);
        return TimeSpan.FromSeconds(Math.Min(s + jitter01, capSeconds));
    }
}
