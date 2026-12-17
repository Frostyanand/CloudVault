using Microsoft.Win32;
namespace CloudVault.Core;

public static class DriveLetters
{
    /// <summary>Every letter taken by any drive, including disconnected mapped network drives (HKCU\Network) and subst.</summary>
    public static HashSet<string> InUse()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in DriveInfo.GetDrives()) used.Add(d.Name[..2]);
        using (var k = Registry.CurrentUser.OpenSubKey("Network"))
            if (k is not null) foreach (var n in k.GetSubKeyNames()) used.Add(n + ":");
        // A:-Z: bitmask from the OS (covers subst and drives hidden from DriveInfo)
        var mask = GetLogicalDrives();
        for (var i = 0; i < 26; i++) if ((mask & (1u << i)) != 0) used.Add($"{(char)('A' + i)}:");
        return used;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern uint GetLogicalDrives();
}
