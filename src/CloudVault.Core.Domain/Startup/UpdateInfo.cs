using System.Text.Json;

namespace CloudVault.Core.Domain.Startup;

public sealed record ReleaseInfo(string Version, string Name, string InstallerUrl, string? ChecksumUrl, string PageUrl, string Notes);

/// <summary>Reads GitHub's "latest release" JSON (spec 21.3). Never installs anything by itself.</summary>
public static class UpdateInfo
{
    public static Version? ParseVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var t = tag.Trim().TrimStart('v', 'V');
        var dash = t.IndexOfAny(['-', '+']); if (dash >= 0) t = t[..dash];
        return Version.TryParse(t, out var v) ? v : null;
    }

    public static bool IsNewer(string? latestTag, string currentVersion) =>
        ParseVersion(latestTag) is { } l && ParseVersion(currentVersion) is { } c && l > c;

    /// <summary>Null when the release is a draft/prerelease, has no installer asset, or the JSON is unusable.</summary>
    public static ReleaseInfo? ParseRelease(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json); var r = doc.RootElement;
            if (r.TryGetProperty("draft", out var d) && d.GetBoolean()) return null;
            if (r.TryGetProperty("prerelease", out var p) && p.GetBoolean()) return null;
            var tag = r.GetProperty("tag_name").GetString(); if (ParseVersion(tag) is null) return null;
            string? installer = null, sums = null;
            foreach (var a in r.GetProperty("assets").EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? ""; var url = a.GetProperty("browser_download_url").GetString();
                if (url is null || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && name.Contains("Setup", StringComparison.OrdinalIgnoreCase)) installer ??= url;
                if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase)) sums ??= url;
            }
            if (installer is null) return null;
            return new ReleaseInfo(tag!.TrimStart('v', 'V'), r.TryGetProperty("name", out var n) ? n.GetString() ?? tag! : tag!, installer, sums,
                r.TryGetProperty("html_url", out var h) ? h.GetString() ?? "" : "", r.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "");
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    /// <summary>Finds the SHA-256 of <paramref name="fileName"/> in a "sha256sum" style file (hash, space, optional '*', name).</summary>
    public static string? FindChecksum(string checksumFileText, string fileName)
    {
        foreach (var raw in checksumFileText.Split('\n'))
        {
            var line = raw.Trim(); if (line.Length < 66) continue;
            var hash = line[..64]; var rest = line[64..].TrimStart(' ', '\t', '*');
            if (hash.All(Uri.IsHexDigit) && string.Equals(Path.GetFileName(rest.Trim()), fileName, StringComparison.OrdinalIgnoreCase)) return hash.ToLowerInvariant();
        }
        return null;
    }
}
