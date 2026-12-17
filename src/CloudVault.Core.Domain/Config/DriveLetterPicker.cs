namespace CloudVault.Core.Domain.Config;

/// <summary>
/// Chooses the mount letter so CloudVault never takes a letter that already exists on the PC
/// (fixed, removable, network, subst, or a disconnected mapped network drive).
/// </summary>
public static class DriveLetterPicker
{
    /// <param name="preferred">saved letter first, then configured letter, then fallbacks (e.g. "Z:", "Y:")</param>
    /// <param name="inUse">every letter currently taken, from any source (case-insensitive, with or without ':')</param>
    /// <returns>letter like "Y:", or null if every letter C..Z is taken</returns>
    public static string? Choose(IEnumerable<string> preferred, IEnumerable<string> inUse)
    {
        var used = inUse.Select(Norm).Where(c => c != '\0').ToHashSet();
        foreach (var p in preferred)
        {
            var c = Norm(p);
            if (c is >= 'D' and <= 'Z' && !used.Contains(c)) return $"{c}:";
        }
        for (var c = 'Z'; c >= 'D'; c--)
            if (!used.Contains(c)) return $"{c}:";
        return null;
    }

    private static char Norm(string s) => string.IsNullOrWhiteSpace(s) ? '\0' : char.ToUpperInvariant(s.Trim()[0]);
}
