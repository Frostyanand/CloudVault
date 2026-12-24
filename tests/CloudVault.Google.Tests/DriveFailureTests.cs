using System.Net.Http;
using CloudVault.Core.Domain.Google;
using CloudVault.Core.Google;
using Xunit;

namespace CloudVault.Google.Tests;

public class DriveFailureTests
{
    [Fact] public void No_internet_wrapped_by_the_gateway_counts_as_transient()
    {
        var e = new DriveException(RetryAction.Backoff, 0, null, "No such host is known.", new HttpRequestException("No such host is known."));
        Assert.True(DriveFailure.IsTransient(e));
    }

    [Fact] public void Google_busy_after_retries_counts_as_transient() =>
        Assert.True(DriveFailure.IsTransient(new DriveException(RetryAction.Backoff, 503, null, "unavailable")));

    [Fact] public void A_bare_timeout_counts_as_transient() => Assert.True(DriveFailure.IsTransient(new TaskCanceledException()));

    [Fact] public void A_rejected_sign_in_is_not_transient() =>
        Assert.False(DriveFailure.IsTransient(new DriveException(RetryAction.NoRetryFail, 401, null, "unauthorized")));

    [Fact] public void A_real_drive_error_is_not_transient() =>
        Assert.False(DriveFailure.IsTransient(new DriveException(RetryAction.NoRetryFail, 400, null, "bad request")));
}
