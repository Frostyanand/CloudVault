using System.Net.Http;
using System.Net.Sockets;
using CloudVault.Core.Domain.Google;
namespace CloudVault.Core.Google;

/// <summary>Sorts a failed Drive call into "the network or Google is unreachable" versus a real problem with the account.</summary>
public static class DriveFailure
{
    /// <summary>
    /// True when the failure is only that Google could not be reached or is busy: no internet, DNS, timeout, reset, or the retries
    /// ran out on 429/5xx. The gateway wraps those in a <see cref="DriveException"/>, so look through the whole chain. Such a failure
    /// must show as Offline and recover on its own, never count toward the "Problem" state.
    /// </summary>
    public static bool IsTransient(Exception e)
    {
        for (var x = e; x is not null; x = x.InnerException)
        {
            if (x is DriveException d && d.Action == RetryAction.Backoff && d.Status is 0 or 429 or 500 or 502 or 503 or 504) return true;
            if (x is HttpRequestException or IOException or SocketException or TaskCanceledException or TimeoutException) return true;
        }
        return false;
    }
}
