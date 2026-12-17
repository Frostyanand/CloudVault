using CloudVault.Core.Domain.Cache;
using Xunit;
namespace CloudVault.Domain.Tests;

public class EvictionTests
{
    private const long G = 1_000_000_000;
    private static EvictCandidate C(long id, long gb, long last, bool pinned = false, bool dirty = false, int handles = 0) => new(id, gb * G, last, pinned, dirty, handles);

    [Fact] public void Under_the_limits_nothing_is_evicted() =>
        Assert.Empty(EvictionPlanner.Plan([C(1, 10, 1)], 100 * G, 10 * G, 500 * G, 30 * G).Victims);

    [Fact] public void Over_the_limit_evicts_oldest_first_down_to_ninety_percent()
    {
        var cands = new[] { C(1, 30, 100), C(2, 30, 50), C(3, 30, 200), C(4, 30, 10) };
        var p = EvictionPlanner.Plan(cands, 100 * G, 120 * G, 500 * G, 30 * G);
        Assert.Equal([4L], p.Victims);                              // 120 - 30 = 90, which is exactly the 90% target
        Assert.True(p.LimitsMet);
        var p2 = EvictionPlanner.Plan(cands, 100 * G, 121 * G, 500 * G, 30 * G);
        Assert.Equal([4L, 2L], p2.Victims);                         // 121 - 30 = 91 is still above 90
    }

    [Fact] public void Pinned_dirty_and_open_files_are_never_victims_even_when_limits_cannot_be_met()
    {
        var cands = new[] { C(1, 50, 1, pinned: true), C(2, 50, 2, dirty: true), C(3, 50, 3, handles: 1), C(4, 5, 4) };
        var p = EvictionPlanner.Plan(cands, 100 * G, 155 * G, 500 * G, 30 * G);
        Assert.Equal([4L], p.Victims); Assert.False(p.LimitsMet);
    }

    [Fact] public void Low_free_disk_triggers_eviction_even_when_under_the_size_limit()
    {
        var cands = new[] { C(1, 20, 1), C(2, 20, 2), C(3, 20, 3) };
        var p = EvictionPlanner.Plan(cands, 100 * G, 60 * G, 25 * G, 30 * G);
        Assert.Equal([1L], p.Victims); Assert.True(p.LimitsMet);
    }

    [Fact] public void Max_age_evicts_old_files_regardless_of_size()
    {
        var cands = new[] { C(1, 1, 100), C(2, 1, 9_000_000) };
        var p = EvictionPlanner.Plan(cands, 100 * G, 2 * G, 500 * G, 30 * G, maxAgeSeconds: 86400, nowSeconds: 9_000_100);
        Assert.Equal([1L], p.Victims);
    }
}
