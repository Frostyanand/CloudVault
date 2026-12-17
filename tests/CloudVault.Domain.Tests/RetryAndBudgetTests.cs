using CloudVault.Core.Domain.Google;
using CloudVault.Core.Domain.Queue;
using Xunit;
namespace CloudVault.Domain.Tests;

public class RetryPolicyTests
{
    [Theory]
    [InlineData(401, null, false, 0L, false, RetryAction.RefreshTokenThenRetryOnce)]
    [InlineData(401, null, false, 0L, true, RetryAction.NoRetryFail)]
    [InlineData(429, null, false, 0L, false, RetryAction.Backoff)]
    [InlineData(403, "userRateLimitExceeded", false, 0L, false, RetryAction.Backoff)]
    [InlineData(403, "rateLimitExceeded", true, 800_000_000_000L, false, RetryAction.WaitBudget)]
    [InlineData(403, "storageQuotaExceeded", true, 0L, false, RetryAction.BlockAccountFull)]
    [InlineData(403, "downloadQuotaExceeded", false, 0L, false, RetryAction.NoRetryDownloadQuota)]
    [InlineData(403, "cannotDownloadAbusiveFile", false, 0L, false, RetryAction.NoRetryAbusive)]
    [InlineData(403, "insufficientFilePermissions", false, 0L, false, RetryAction.NoRetryMarkReadOnly)]
    [InlineData(404, "notFound", false, 0L, false, RetryAction.NoRetryPollChanges)]
    [InlineData(500, null, false, 0L, false, RetryAction.Backoff)]
    [InlineData(503, null, false, 0L, false, RetryAction.Backoff)]
    [InlineData(0, null, false, 0L, false, RetryAction.Backoff)]
    [InlineData(400, null, false, 0L, false, RetryAction.NoRetryFail)]
    public void Table(int status, string? reason, bool upload, long used, bool second401, RetryAction expected) =>
        Assert.Equal(expected, RetryPolicy.Classify(status, reason, upload, used, second401));

    [Fact]
    public void Backoff_is_capped_at_64s()
    {
        Assert.Equal(TimeSpan.FromSeconds(2.5), RetryPolicy.Backoff(1, 0.5));
        Assert.Equal(TimeSpan.FromSeconds(64), RetryPolicy.Backoff(10, 0.9));
    }
}

public class UploadBudgetTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private const long Budget = 740 * UploadBudget.Gb;

    [Fact]
    public void Under_budget_starts_now() =>
        Assert.Null(UploadBudget.NextStart([new(Now.AddHours(-1), 100 * UploadBudget.Gb)], 50 * UploadBudget.Gb, Now, Budget));

    [Fact]
    public void Under_1gb_used_starts_even_if_file_exceeds_budget() =>
        Assert.Null(UploadBudget.NextStart([new(Now.AddHours(-1), UploadBudget.Gb / 2)], 900 * UploadBudget.Gb, Now, Budget));

    [Fact]
    public void Over_budget_waits_until_old_entries_age_out()
    {
        var t1 = Now.AddHours(-20); var t2 = Now.AddHours(-2);
        var next = UploadBudget.NextStart([new(t1, 400 * UploadBudget.Gb), new(t2, 339 * UploadBudget.Gb)], 10 * UploadBudget.Gb, Now, Budget);
        Assert.Equal(t1 + TimeSpan.FromHours(24), next);
    }

    [Fact]
    public void Entries_older_than_24h_are_ignored() =>
        Assert.Null(UploadBudget.NextStart([new(Now.AddHours(-25), 739 * UploadBudget.Gb)], 100 * UploadBudget.Gb, Now, Budget));
}
