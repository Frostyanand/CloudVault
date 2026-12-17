using System.Diagnostics;
using CloudVault.Core.Domain.Startup;
using Serilog;

namespace CloudVault.Core;

/// <summary>Starts the Tray after the drive is mounted and restarts it if it crashes, at most 3 times per hour (spec 21.1).</summary>
internal sealed class TrayLauncher(ILogger log) : IDisposable
{
    private readonly TrayWatchdog _watchdog = new(() => DateTimeOffset.UtcNow);
    private Process? _tray;
    private bool _disposed;

    public static string? FindTrayExe()
    {
        var here = AppContext.BaseDirectory;
        var sibling = Path.Combine(here, "CloudVault.Tray.exe");
        if (File.Exists(sibling)) return sibling;
        for (var d = new DirectoryInfo(here); d is not null; d = d.Parent)          // development layout
        {
            var dev = Path.Combine(d.FullName, "src", "CloudVault.Tray", "bin", "Debug", "net10.0-windows", "CloudVault.Tray.exe");
            if (File.Exists(dev)) return dev;
        }
        return null;
    }

    public void Start()
    {
        if (Process.GetProcessesByName("CloudVault.Tray").Length > 0) return;      // already running (user or earlier start)
        Launch();
    }

    private void Launch()
    {
        var exe = FindTrayExe(); if (exe is null) { log.Information("tray not found; running without a tray icon"); return; }
        try
        {
            _tray = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! });
            if (_tray is null) return;
            _tray.EnableRaisingEvents = true;
            _tray.Exited += (_, _) =>
            {
                if (_disposed) return;
                int code; try { code = _tray.ExitCode; } catch { code = -1; }
                if (_watchdog.ShouldRestart(code)) { log.Warning("tray crashed (status {Status}); restarting it", code); Task.Delay(2000).ContinueWith(_ => { if (!_disposed) Launch(); }); }
                else log.Information("tray closed (status {Status})", code);
            };
        }
        catch (Exception e) { log.Warning(e, "could not start the tray"); }
    }

    public void Dispose() { _disposed = true; }
}
