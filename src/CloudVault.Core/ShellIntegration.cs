using CloudVault.Core.Domain.Startup;
using Microsoft.Win32;

namespace CloudVault.Core;

/// <summary>
/// Writes the "Always keep on this PC" / "Free up space" Explorer entries under HKCU for the current drive letter only, and removes them on exit.
/// They appear under "Show more options" on Windows 11 (a sparse-package modern-menu entry needs a signed package; see D-021).
/// </summary>
internal static class ShellIntegration
{
    public static void Register(string mountLetter, string trayExe)
    {
        foreach (var v in ShellVerbs.All)
        {
            using var k = Registry.CurrentUser.CreateSubKey($@"{ShellVerbs.KeyRoot}\{v.KeyName}");
            k.SetValue("", v.Title); k.SetValue("MUIVerb", v.Title);
            k.SetValue("AppliesTo", ShellVerbs.AppliesTo(mountLetter));
            k.SetValue("MultiSelectModel", "Player");
            k.SetValue("Icon", trayExe + ",0");
            using var c = k.CreateSubKey("command"); c.SetValue("", ShellVerbs.Command(trayExe, v));
        }
    }

    /// <summary>
    /// Network drives show as "share (\\host) (Y:)" in Explorer. A per-user display label under MountPoints2 replaces that with "Label (Y:)".
    /// Labels left over from an earlier drive name are removed.
    /// </summary>
    public static void SetDriveLabel(string host, string share, string label)
    {
        const string root = @"Software\Microsoft\Windows\CurrentVersion\Explorer\MountPoints2";
        using var mp = Registry.CurrentUser.CreateSubKey(root);
        var mine = $"##{host}#{share}";
        foreach (var n in mp.GetSubKeyNames())
            if (n.StartsWith($"##{host}#", StringComparison.OrdinalIgnoreCase) && !n.Equals(mine, StringComparison.OrdinalIgnoreCase))
                try { mp.DeleteSubKeyTree(n, false); } catch (Exception) { }
        using var k = mp.CreateSubKey(mine);
        k.SetValue("_LabelFromReg", label);
    }

    public static void Unregister()
    {
        foreach (var v in ShellVerbs.All) try { Registry.CurrentUser.DeleteSubKeyTree($@"{ShellVerbs.KeyRoot}\{v.KeyName}", false); } catch (Exception) { }
    }
}
