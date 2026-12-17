using CloudVault.Core.Domain.Config;
using Xunit;
namespace CloudVault.Domain.Tests;

public class CacheSettingsTests
{
    private const long Gb = 1024L * 1024 * 1024;

    [Fact] public void Valid_choice_has_no_errors() =>
        Assert.Empty(CacheSettingsValidator.Validate(@"D:\CVCache", 100, 30, "Z:", true, 500 * Gb));

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData(@"cache")] [InlineData(@"\\server\share")]
    public void Non_local_or_relative_paths_rejected(string? p) =>
        Assert.Single(CacheSettingsValidator.Validate(p, 100, 30, "Z:", true, 500 * Gb));

    [Fact] public void Cache_on_mount_letter_rejected() =>
        Assert.Contains(CacheSettingsValidator.Validate(@"z:\c", 10, 1, "Z:", true, 500 * Gb), e => e.Contains("CloudVault drive"));

    [Fact] public void Non_ntfs_rejected() =>
        Assert.Contains(CacheSettingsValidator.Validate(@"E:\c", 10, 1, "Z:", false, 500 * Gb), e => e.Contains("NTFS"));

    [Fact] public void Too_big_for_drive_rejected() =>
        Assert.Contains(CacheSettingsValidator.Validate(@"D:\c", 100, 30, "Z:", true, 120 * Gb), e => e.Contains("Not enough room"));

    [Fact] public void Slider_max_reserves_free_space() =>
        Assert.Equal(70, CacheSettingsValidator.MaxSelectableGb(100 * Gb, 30));
}
