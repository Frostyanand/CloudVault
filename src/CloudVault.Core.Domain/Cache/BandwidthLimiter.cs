namespace CloudVault.Core.Domain.Cache;

/// <summary>
/// Shared byte-rate limiter (spec 24 bandwidth.*). <see cref="Reserve"/> returns how long the caller must wait before
/// sending/receiving <c>bytes</c> so the long-run rate stays at the limit. A limit of 0 means unlimited. The limit is
/// read on every call, so changing it in Settings takes effect immediately.
/// </summary>
public sealed class BandwidthLimiter(Func<long> bytesPerSecond, Func<DateTime>? clock = null)
{
    private readonly Func<DateTime> _now = clock ?? (() => DateTime.UtcNow);
    private readonly object _gate = new();
    private DateTime _next = DateTime.MinValue;

    public long Limit => bytesPerSecond();

    public TimeSpan Reserve(long bytes)
    {
        var limit = bytesPerSecond();
        if (limit <= 0 || bytes <= 0) { lock (_gate) _next = DateTime.MinValue; return TimeSpan.Zero; }
        lock (_gate)
        {
            var now = _now();
            if (_next < now) _next = now;
            var wait = _next - now;
            _next += TimeSpan.FromSeconds((double)bytes / limit);
            return wait;
        }
    }

    public async Task WaitAsync(long bytes, CancellationToken ct = default)
    {
        var w = Reserve(bytes);
        if (w > TimeSpan.Zero) await Task.Delay(w, ct).ConfigureAwait(false);
    }

    /// <summary>Resumable-upload chunk size that keeps each pause short at this limit (multiple of 256 KiB, spec 14.4).</summary>
    public static long ChunkFor(long limitBytesPerSecond, long maxChunk)
    {
        const long unit = 256 * 1024;
        if (limitBytesPerSecond <= 0) return maxChunk;
        var want = Math.Max(unit, limitBytesPerSecond * 4 / unit * unit);
        return Math.Min(maxChunk, want);
    }
}
