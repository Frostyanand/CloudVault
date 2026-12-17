namespace CloudVault.Tray.Services;

public static class Fmt
{
    /// <summary>Binary units with one decimal, labelled like Windows does ("2.4 TB" means TiB).</summary>
    public static string Bytes(long b)
    {
        string[] u = ["B", "KB", "MB", "GB", "TB", "PB"]; double v = Math.Abs(b); var i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return (b < 0 ? "-" : "") + (i == 0 ? $"{v:0} {u[i]}" : $"{v:0.0} {u[i]}");
    }
    public static string Rate(double bytesPerSec) => bytesPerSec < 1 ? "" : Bytes((long)bytesPerSec) + "/s";
    public static string Duration(long seconds)
    {
        if (seconds <= 0) return "now";
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min" : $"{t.Seconds} s";
    }
    public static string When(long unixSeconds) => DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime().ToString("g");
}
