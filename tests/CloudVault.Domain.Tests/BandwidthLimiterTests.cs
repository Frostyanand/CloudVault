using CloudVault.Core.Domain.Cache;
using Xunit;
namespace CloudVault.Domain.Tests;

public class BandwidthLimiterTests
{
    [Fact] public void Unlimited_never_waits() => Assert.Equal(TimeSpan.Zero, new BandwidthLimiter(() => 0).Reserve(1_000_000_000));

    [Fact] public void Long_run_rate_matches_the_limit()
    {
        var t = new DateTime(2026, 1, 1); var l = new BandwidthLimiter(() => 1000, () => t);
        Assert.Equal(TimeSpan.Zero, l.Reserve(1000));                         // first caller goes at once
        Assert.Equal(TimeSpan.FromSeconds(1), l.Reserve(1000));               // second waits for the first one's second
        Assert.Equal(TimeSpan.FromSeconds(2), l.Reserve(500));                // third waits for both
        t = t.AddSeconds(10);                                                  // idle time is not banked
        Assert.Equal(TimeSpan.Zero, l.Reserve(1000));
    }

    [Fact] public void A_changed_limit_applies_immediately()
    {
        long limit = 100; var t = DateTime.UtcNow; var l = new BandwidthLimiter(() => limit, () => t);
        l.Reserve(100); Assert.Equal(TimeSpan.FromSeconds(1), l.Reserve(100));
        limit = 0; Assert.Equal(TimeSpan.Zero, l.Reserve(100));
    }

    [Theory]
    [InlineData(0, 64L * 1024 * 1024, 64L * 1024 * 1024)]
    [InlineData(100_000, 64L * 1024 * 1024, 256 * 1024)]                      // slow link: smallest chunk
    [InlineData(5_000_000, 64L * 1024 * 1024, 19_922_944)]                    // 20 MB rounded down to a 256 KiB multiple
    [InlineData(500_000_000, 64L * 1024 * 1024, 64L * 1024 * 1024)]           // fast link: capped at the configured chunk
    public void Chunk_size_is_a_multiple_of_256KiB_and_bounded(long limit, long max, long expected) =>
        Assert.Equal(expected, BandwidthLimiter.ChunkFor(limit, max));
}
