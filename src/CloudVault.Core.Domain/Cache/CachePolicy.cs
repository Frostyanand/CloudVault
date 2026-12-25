namespace CloudVault.Core.Domain.Cache;

/// <summary>Which finished uploads the cache may take over instead of deleting the staging copy.</summary>
public static class CachePolicy
{
    /// <summary>A cross-volume take-over is a full copy of the file done while writes are held up, so only small files qualify.</summary>
    public const long MaxCrossVolumeAdoptBytes = 1L << 30;

    /// <summary>
    /// A finished upload is Drive's copy now; keeping it in the cache only helps if it is a reasonable share of the cache.
    /// A single file bigger than a quarter of the cache limit would push everything else out (or sit there unaccounted for), and
    /// moving a huge file between drives copies all of it, so those staging copies are simply deleted (the data is safe on Drive).
    /// </summary>
    public static bool ShouldAdoptUpload(long size, long maxCacheBytes, bool sameVolume)
        => size >= 0 && size <= maxCacheBytes / 4 && (sameVolume || size <= MaxCrossVolumeAdoptBytes);
}
