namespace CloudVault.Core.Google;

/// <summary>Per-account pacer (spec 9): 8 req/s, burst 10; halves for 60 s on a rate-limit response, then recovers 1 req/s per 10 s.</summary>
public sealed class TokenBucket(double ratePerSecond, int burst, Func<DateTimeOffset> clock)
{
    private readonly object _gate = new();
    private double _tokens = burst;
    private DateTimeOffset _last = clock();
    private DateTimeOffset? _limitedAt;
    private double _reducedRate;

    public double CurrentRate { get { lock (_gate) return RateAt(clock()); } }

    private double RateAt(DateTimeOffset now)
    {
        if (_limitedAt is not { } t0) return ratePerSecond;
        var since = (now - t0).TotalSeconds;
        if (since < 60) return _reducedRate;
        var rate = Math.Min(ratePerSecond, _reducedRate + Math.Floor((since - 60) / 10));
        if (rate >= ratePerSecond) _limitedAt = null;
        return rate;
    }

    public void OnRateLimited()
    {
        lock (_gate)
        {
            var now = clock();
            _reducedRate = Math.Max(1, RateAt(now) / 2);
            _limitedAt = now;
        }
    }

    /// <summary>Reserves one request slot and returns how long the caller must wait before sending.</summary>
    public TimeSpan Reserve()
    {
        lock (_gate)
        {
            var now = clock();
            var rate = RateAt(now);
            _tokens = Math.Min(burst, _tokens + (now - _last).TotalSeconds * rate);
            _last = now;
            _tokens -= 1;
            return _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_tokens / rate);
        }
    }
}
