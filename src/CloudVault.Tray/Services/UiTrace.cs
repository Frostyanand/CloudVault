using System.Diagnostics;
using System.IO;
using System.Windows.Threading;

namespace CloudVault.Tray.Services;

/// <summary>
/// Finds what freezes the window: work done on the UI thread is timed, and a watchdog notes when the UI thread did not respond for a while.
/// Slow items are written to logs\tray-slow.log (never anything about files or accounts), so a freeze can be traced to its cause.
/// </summary>
public static class UiTrace
{
    private static volatile string _what = "";
    private static long _lastBeat;
    private static readonly object Gate = new();

    public static void Start(Dispatcher ui)
    {
        _lastBeat = Stopwatch.GetTimestamp();
        var beat = new DispatcherTimer(DispatcherPriority.Normal, ui) { Interval = TimeSpan.FromMilliseconds(250) };
        beat.Tick += (_, _) => Interlocked.Exchange(ref _lastBeat, Stopwatch.GetTimestamp());
        beat.Start();
        var t = new Thread(() =>
        {
            var reported = false;
            while (true)
            {
                Thread.Sleep(500);
                var stalled = Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastBeat)).TotalMilliseconds;
                if (stalled > 1500 && !reported) { reported = true; Write($"UI thread not responding for {stalled:0} ms; last timed step: {_what}"); }
                else if (stalled < 600) reported = false;
            }
        }) { IsBackground = true, Name = "UiWatchdog" };
        t.Start();
    }

    /// <summary>Runs a piece of UI-thread work and logs it when it takes longer than 80 ms.</summary>
    public static void Time(string name, Action work)
    {
        _what = name; var t0 = Stopwatch.GetTimestamp();
        try { work(); }
        finally { var ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds; if (ms > 80) Write($"{name} took {ms:0} ms"); }
    }

    private static void Write(string line)
    {
        try
        {
            lock (Gate)
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudVault", "logs"); Directory.CreateDirectory(dir);
                var f = Path.Combine(dir, "tray-slow.log");
                if (File.Exists(f) && new FileInfo(f).Length > 512 * 1024) File.Delete(f);
                File.AppendAllText(f, $"{DateTime.Now:u} {line}\n");
            }
        }
        catch { /* diagnostics must never cause a problem */ }
    }
}
