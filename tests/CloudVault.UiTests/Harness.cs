using System.Diagnostics;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using Xunit;

namespace CloudVault.UiTests;

/// <summary>Opt-in: these tests take over the desktop and the CloudVault drive, so they only run when CV_UI=1.</summary>
public sealed class OptInFactAttribute : FactAttribute
{
    public OptInFactAttribute() { if (Environment.GetEnvironmentVariable("CV_UI") != "1") Skip = "Set CV_UI=1 to run the UI tests (they start CloudVault and drive its windows)."; }
}

/// <summary>
/// Starts the development build of Core and the tray exactly as a user's PC does, and drives the real dashboard through
/// Windows UI Automation. It only ever stops processes it started itself.
/// </summary>
public sealed class CloudVaultSession : IDisposable
{
    public static string Root { get; } = FindRoot();
    private static string FindRoot() { for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent) if (File.Exists(Path.Combine(d.FullName, "CloudVault.slnx"))) return d.FullName; throw new InvalidOperationException("solution root not found"); }
    public static string CoreExe => Path.Combine(Root, "src", "CloudVault.Core", "bin", "Debug", "net10.0-windows", "CloudVault.Core.exe");
    public static string TrayExe => Path.Combine(Root, "src", "CloudVault.Tray", "bin", "Debug", "net10.0-windows", "CloudVault.Tray.exe");

    private readonly UIA3Automation _auto = new();
    private readonly List<Process> _mine = [];
    public Application? Tray { get; private set; }
    private static string ConfigPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudVault", "config.json");
    private readonly string? _configBackup = File.Exists(ConfigPath) ? File.ReadAllText(ConfigPath) : null;   // tests change settings; the user's own are put back afterwards

    public CloudVaultSession()
    {
        // the previous test's programs may still be shutting down
        for (var i = 0; i < 80 && Others().Count > 0; i++) Thread.Sleep(250);
        var others = Others();
        if (others.Count > 0) throw new InvalidOperationException("CloudVault is already running on this PC. Exit it first; the UI tests will not stop programs they did not start.");
    }

    private static List<Process> Others() => Process.GetProcessesByName("CloudVault.Core").Concat(Process.GetProcessesByName("CloudVault.Tray")).ToList();

    public void StartCore()
    {
        var p = Process.Start(new ProcessStartInfo(CoreExe, "--background --dev --no-tray") { UseShellExecute = false, CreateNoWindow = true })!;
        _mine.Add(p);
    }

    public Window StartTray(bool dashboard = true)
    {
        var p = Process.Start(new ProcessStartInfo(TrayExe, dashboard ? "--dashboard" : "") { UseShellExecute = false })!;
        _mine.Add(p); Tray = Retry(() => Application.Attach(p), 15, "the tray process");
        return Dashboard();
    }

    public Window Dashboard() => Retry(() => Tray!.GetAllTopLevelWindows(_auto).FirstOrDefault(w => w.Name == "CloudVault" && w.FindFirstDescendant(c => c.ByAutomationId("Nav")) is not null), 30, "dashboard window");

    public AutomationElement Find(AutomationElement root, string id, int seconds = 15) => Retry(() => root.FindFirstDescendant(_auto.ConditionFactory.ByAutomationId(id)), seconds, "element " + id);
    public AutomationElement? TryFind(AutomationElement root, string id) => root.FindFirstDescendant(_auto.ConditionFactory.ByAutomationId(id));
    public AutomationElement FindText(AutomationElement root, string text, int seconds = 15) => Retry(() => root.FindFirstDescendant(_auto.ConditionFactory.ByName(text)), seconds, "text '" + text + "'");

    public void Go(Window w, string page) { var nav = Find(w, "Nav"); var item = Retry(() => nav.FindAllDescendants(_auto.ConditionFactory.ByControlType(ControlType.ListItem)).FirstOrDefault(i => i.Name == page), 10, "nav " + page); item.AsListBoxItem().Select(); Thread.Sleep(600); }

    /// <summary>Waits for the dashboard banner to disappear, which means the tray is connected to a running Core.</summary>
    public void WaitConnected(Window w, int seconds = 90) => Retry(() => { var b = TryFind(w, "BannerText"); return b is null || b.IsOffscreen ? w : null; }, seconds, "connection to Core");   // the banner is collapsed (absent from the UI tree) while connected

    public static T Retry<T>(Func<T?> f, int seconds, string what) where T : class
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end) { try { var r = f(); if (r is not null) return r; } catch (Exception) { } Thread.Sleep(250); }
        throw new TimeoutException("Timed out waiting for " + what);
    }

    /// <summary>Closes any message box the app shows and returns its text.</summary>
    public string? DismissDialog(Window w, string button = "OK", int seconds = 3)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end)
        {
            var dlg = w.ModalWindows.FirstOrDefault();
            if (dlg is not null)
            {
                var text = string.Join(" ", dlg.FindAllDescendants(_auto.ConditionFactory.ByControlType(ControlType.Text)).Select(t => t.Name));
                dlg.FindFirstDescendant(_auto.ConditionFactory.ByName(button))?.AsButton().Invoke(); return text;
            }
            Thread.Sleep(200);
        }
        return null;
    }

    public void Dispose()
    {
        // ask Core to exit properly, then make sure only the processes we started are gone
        try { Process.Start(new ProcessStartInfo(CoreExe, "--stop") { UseShellExecute = false, CreateNoWindow = true })?.WaitForExit(8000); } catch { }
        Thread.Sleep(1500);
        foreach (var p in _mine) { try { if (!p.HasExited) p.Kill(true); } catch { } }
        foreach (var n in new[] { "CloudVault.Core", "CloudVault.Tray" }) foreach (var p in Process.GetProcessesByName(n)) { try { if (string.Equals(p.MainModule?.FileName, CoreExe, StringComparison.OrdinalIgnoreCase) || string.Equals(p.MainModule?.FileName, TrayExe, StringComparison.OrdinalIgnoreCase)) p.Kill(true); } catch { } }
        for (var i = 0; i < 40 && Others().Count > 0; i++) Thread.Sleep(250);
        _auto.Dispose();
        if (_configBackup is not null) File.WriteAllText(ConfigPath, _configBackup);
    }
}
