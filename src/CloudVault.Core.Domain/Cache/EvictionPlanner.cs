namespace CloudVault.Core.Domain.Cache;

public sealed record EvictCandidate(long ItemId, long Bytes, long LastAccess, bool Pinned, bool Dirty, int OpenHandles);

public sealed record EvictionPlan(IReadOnlyList<long> Victims, long BytesFreed, bool LimitsMet)
{
    public static readonly EvictionPlan Nothing = new([], 0, true);
}

/// <summary>Spec 17.3: least-recently-used first, never pinned/dirty/open, down to 90% of the size limit and the free-disk floor.</summary>
public static class EvictionPlanner
{
    public const double TargetFraction = 0.9;

    /// <param name="unpinnedBytes">sum of bytes_present of all unpinned cache files</param>
    public static EvictionPlan Plan(IEnumerable<EvictCandidate> all, long maxBytes, long unpinnedBytes, long freeDiskBytes, long minFreeDiskBytes, long? maxAgeSeconds = null, long nowSeconds = 0)
    {
        var overLimit = unpinnedBytes > maxBytes;
        var lowDisk = freeDiskBytes < minFreeDiskBytes;
        var victims = new List<long>(); long freed = 0;
        var eligible = all.Where(c => !c.Pinned && !c.Dirty && c.OpenHandles == 0).OrderBy(c => c.LastAccess).ThenBy(c => c.ItemId).ToList();

        // age limit: evict anything unused for too long regardless of size
        if (maxAgeSeconds is > 0)
            foreach (var c in eligible.Where(c => nowSeconds - c.LastAccess > maxAgeSeconds)) { victims.Add(c.ItemId); freed += c.Bytes; }

        var remainingUnpinned = unpinnedBytes - freed; var freeNow = freeDiskBytes + freed;
        bool Need() => (overLimit && remainingUnpinned > maxBytes * TargetFraction) || (lowDisk && freeNow < minFreeDiskBytes);
        if (overLimit || lowDisk)
        {
            foreach (var c in eligible.Where(c => !victims.Contains(c.ItemId)))
            {
                if (!Need()) break;
                victims.Add(c.ItemId); freed += c.Bytes; remainingUnpinned -= c.Bytes; freeNow += c.Bytes;
            }
        }
        var met = !(overLimit && remainingUnpinned > maxBytes) && !(lowDisk && freeNow < minFreeDiskBytes);
        return new EvictionPlan(victims, freed, met);
    }
}
