namespace CloudVault.Core.Domain.Config;

/// <summary>
/// Validates the cache location and size the user picks in Settings (spec 13.1, 17.3, 24).
/// Pure: the caller supplies facts about the drive (free bytes, NTFS).
/// </summary>
public static class CacheSettingsValidator
{
    public static IReadOnlyList<string> Validate(
        string? directory, double maxSizeGb, double minFreeDiskGb, string mountLetter,
        bool? isNtfs, long? freeBytesOnDrive)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathRooted(directory) || directory.StartsWith(@"\\", StringComparison.Ordinal))
        {
            errors.Add("Choose a folder on a local drive (for example D:\\CloudVaultCache).");
            return errors;
        }
        var letter = char.ToUpperInvariant(directory[0]);
        if (mountLetter.Length > 0 && letter == char.ToUpperInvariant(mountLetter[0]))
            errors.Add($"The cache cannot be on the CloudVault drive ({mountLetter}).");
        if (isNtfs == false) errors.Add("The cache drive must be NTFS (sparse files are required).");
        if (maxSizeGb < 1) errors.Add("Cache size must be at least 1 GB.");
        if (minFreeDiskGb < 0) errors.Add("Minimum free disk space cannot be negative.");
        if (freeBytesOnDrive is { } free)
        {
            var freeGb = free / (1024.0 * 1024 * 1024);
            if (maxSizeGb + minFreeDiskGb > freeGb)
                errors.Add($"Not enough room: {freeGb:0.#} GB free, but cache size + reserved free space is {maxSizeGb + minFreeDiskGb:0.#} GB.");
        }
        return errors;
    }

    /// <summary>Largest cache size the GUI slider should offer for a drive.</summary>
    public static double MaxSelectableGb(long freeBytes, double minFreeDiskGb) =>
        Math.Max(0, Math.Floor(freeBytes / (1024.0 * 1024 * 1024) - minFreeDiskGb));
}
