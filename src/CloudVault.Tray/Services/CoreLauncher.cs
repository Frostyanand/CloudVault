using System.Diagnostics;
using System.IO;
using CloudVault.Core.Ipc;

namespace CloudVault.Tray.Services;

/// <summary>Finds and starts CloudVault.Core.exe (spec 21.1). Never starts a second copy: Core's own mutex also prevents that.</summary>
public static class CoreLauncher
{
    public static string? FindCoreExe()
    {
        var here = AppContext.BaseDirectory;
        var next = Path.Combine(here, "CloudVault.Core.exe");
        if (File.Exists(next)) return next;
        // development layout: walk up to the solution folder
        for (var d = new DirectoryInfo(here); d is not null; d = d.Parent)
        {
            var dev = Path.Combine(d.FullName, "src", "CloudVault.Core", "bin", "Debug", "net10.0-windows", "CloudVault.Core.exe");
            if (File.Exists(dev)) return dev;
        }
        return null;
    }

    public static bool IsDevLayout => !File.Exists(Path.Combine(AppContext.BaseDirectory, "CloudVault.Core.exe"));

    public static bool Start()
    {
        var exe = FindCoreExe(); if (exe is null) return false;
        try
        {
            Process.Start(new ProcessStartInfo(exe, IsDevLayout ? "--background --dev" : "--background") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)! });
            return true;
        }
        catch (Exception) { return false; }
    }
}
