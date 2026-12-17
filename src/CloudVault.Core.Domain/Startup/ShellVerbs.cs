namespace CloudVault.Core.Domain.Startup;

/// <summary>Explorer right-click entries for the CloudVault drive (spec 17.2). Pure description; Core writes them under HKCU.</summary>
public sealed record ShellVerb(string KeyName, string Title, string CommandSwitch);

public static class ShellVerbs
{
    public const string KeyRoot = @"Software\Classes\AllFilesystemObjects\shell";

    public static readonly IReadOnlyList<ShellVerb> All =
    [
        new("CloudVault.Pin", "Always keep on this PC", "--pin"),
        new("CloudVault.Free", "Free up space", "--free"),
    ];

    /// <summary>Windows Advanced Query Syntax that limits a verb to paths on the mounted drive, e.g. <c>System.ItemPathDisplay:~&lt;"Y:\"</c>.</summary>
    public static string AppliesTo(string mountLetter) => $"System.ItemPathDisplay:~<\"{mountLetter.TrimEnd('\\', ':')}:\\\"";

    public static string Command(string trayExe, ShellVerb verb) => $"\"{trayExe}\" {verb.CommandSwitch} \"%1\"";
}
