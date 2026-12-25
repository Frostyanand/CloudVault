using CloudVault.Core.Domain.Cache;
using Xunit;
namespace CloudVault.Domain.Tests;

public class CachePolicyTests
{
    private const long Gb = 1_000_000_000;

    [Fact] public void A_file_larger_than_the_cache_is_never_adopted() => Assert.False(CachePolicy.ShouldAdoptUpload(127 * Gb, 50 * Gb, sameVolume: true));
    [Fact] public void A_file_over_a_quarter_of_the_cache_is_not_adopted() => Assert.False(CachePolicy.ShouldAdoptUpload(13 * Gb, 50 * Gb, sameVolume: true));
    [Fact] public void A_normal_file_on_the_same_drive_is_adopted() => Assert.True(CachePolicy.ShouldAdoptUpload(2 * Gb, 50 * Gb, sameVolume: true));
    [Fact] public void A_big_file_on_another_drive_is_not_copied_across() => Assert.False(CachePolicy.ShouldAdoptUpload(2 * Gb, 50 * Gb, sameVolume: false));
    [Fact] public void A_small_file_on_another_drive_is_adopted() => Assert.True(CachePolicy.ShouldAdoptUpload(5_000_000, 50 * Gb, sameVolume: false));
    [Fact] public void A_tiny_cache_adopts_nothing_large() => Assert.False(CachePolicy.ShouldAdoptUpload(Gb, 2 * Gb, sameVolume: true));
}
