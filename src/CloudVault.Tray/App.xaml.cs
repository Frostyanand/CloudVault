using System.Diagnostics;
using System.Windows;
using CloudVault.Tray.Services;
using CloudVault.Tray.Views;
using Microsoft.Win32;

namespace CloudVault.Tray;

public partial class App : Application
{
    private Mutex? _single;
    public CoreConnection Conn { get; private set; } = null!;
    public AppState State { get; private set; } = null!;
    public TrayController Tray { get; private set; } = null!;
    public UpdateChecker Updates { get; private set; } = null!;
    public static new App Current => (App)Application.Current;
    private DashboardWindow? _dash;
    private FlyoutWindow? _flyout;
    private bool _userExited;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        UiTrace.Start(Dispatcher);
        // an unexpected error in a click handler must not silently end the tray program
        DispatcherUnhandledException += (_, ev) => { ev.Handled = true; LogCrash(ev.Exception); MessageBox.Show("Something unexpected went wrong, but CloudVault is still running.\n\n" + ev.Exception.Message, "CloudVault", MessageBoxButton.OK, MessageBoxImage.Warning); };
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => LogCrash(ev.ExceptionObject as Exception ?? new Exception(ev.ExceptionObject?.ToString()));
        TaskScheduler.UnobservedTaskException += (_, ev) => { ev.SetObserved(); LogCrash(ev.Exception); };
        // every window (dashboard, dialogs) shows the CloudVault icon instead of the default one
        var appIcon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/Assets/app.png"));
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => { if (s is Window w && w.Icon is null) w.Icon = appIcon; }));
        // Explorer right-click verbs run as a separate short-lived process and never show the tray
        if (e.Args.Length >= 2 && ShellCommand.Switches.Contains(e.Args[0]))
        {
            _ = ShellCommand.RunAsync(e.Args[0], e.Args[1]).ContinueWith(t => Dispatcher.Invoke(() => Shutdown(t.IsCompletedSuccessfully ? t.Result : 3)));
            return;
        }
        _single = new Mutex(true, @"Local\CloudVault.Tray", out var first);
        if (!first) { Shutdown(); return; }
        Theme.Apply(this);
        SystemEvents.UserPreferenceChanged += (_, _) => Dispatcher.Invoke(() => { Theme.Apply(this); });
        Conn = new CoreConnection(); State = new AppState(Conn, Dispatcher);
        Tray = new TrayController(this); Tray.Show();
        Updates = new UpdateChecker(State, Conn);
        Conn.NotificationReceived += n => Dispatcher.Invoke(() => Tray.Toast(n));
        Conn.Start();
        // start Core when it is not running (spec 21.1); the watchdog below keeps it alive unless the user chose Exit
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500);
            if (!Conn.IsConnected) CoreLauncher.Start();
            while (true)
            {
                await Task.Delay(10_000);
                if (!_userExited && !Conn.IsConnected && !Process.GetProcessesByName("CloudVault.Core").Any()) CoreLauncher.Start();
            }
        });
        // first run after install: open the app once so the user sees it and knows where to start (Accounts: connect Google)
        try
        {
            var marker = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudVault", "first-run.done");
            if (!System.IO.File.Exists(marker)) { System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(marker)!); System.IO.File.WriteAllText(marker, DateTime.UtcNow.ToString("o")); ShowDashboard("Accounts"); }
        }
        catch { /* never block start-up for this */ }
        if (e.Args.Contains("--dashboard")) ShowDashboard();
        if (e.Args.Contains("--toast-test")) Tray.Toast(new CloudVault.Contracts.NotificationInfo("info", "CloudVault test notification", "If you can see this, toasts work.", null));
        if (e.Args.Contains("--screenshots")) _ = Task.Run(async () => { await Task.Delay(6000); await Dispatcher.InvokeAsync(() => Screenshots.RunAsync(this)); });
    }

    public void ShowDashboard(string? page = null)
    {
        if (_dash is null || !_dash.IsLoaded) { _dash = new DashboardWindow(); _dash.Closed += (_, _) => _dash = null; }
        _dash.Show(); if (_dash.WindowState == WindowState.Minimized) _dash.WindowState = WindowState.Normal;
        if (page is not null) _dash.Navigate(page);
        _dash.Activate();
    }

    public void ToggleFlyout()
    {
        if (_flyout is { IsVisible: true }) { _flyout.Close(); return; }
        _flyout = new FlyoutWindow(); _flyout.Closed += (_, _) => _flyout = null; _flyout.ShowNearTray();
    }

    public void OpenDrive()
    {
        var letter = State.Status?.MountLetter;
        if (!string.IsNullOrEmpty(letter)) Process.Start(new ProcessStartInfo("explorer.exe", letter + "\\") { UseShellExecute = true });
    }

    public async Task ExitAsync()
    {
        var running = Conn.IsConnected;
        if (running)
        {
            var r = MessageBox.Show("Stop the drive too?\n\nYes: unmount the CloudVault drive and stop syncing.\nNo: close only this tray icon and keep the drive running.", "Exit CloudVault", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel) return;
            if (r == MessageBoxResult.Yes) { _userExited = true; try { await Conn.CallAsync(a => a.ExitCoreAsync()); } catch { } }
        }
        Tray.Dispose(); Conn.Dispose(); Shutdown();
    }

    /// <summary>Keeps the Core watchdog from relaunching Core while a restart is in progress (StartCoreAsync re-arms it).</summary>
    public void SuppressCoreWatchdog() => _userExited = true;

    internal static void LogCrash(Exception ex)
    {
        try
        {
            var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudVault", "logs"); System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "tray-errors.log"), $"{DateTime.Now:u} {ex}\n\n");
        }
        catch { /* logging must never cause another error */ }
    }

    public async Task<bool> StartCoreAsync()
    {
        _userExited = false;
        // A Core process that exists but never connects is stuck (for example left over from a forced close). Starting another one
        // would exit at once because only one Core may run, so "Start" would appear to do nothing.
        if (!Conn.IsConnected && Process.GetProcessesByName("CloudVault.Core").Length > 0)
        {
            for (var i = 0; i < 16 && !Conn.IsConnected; i++) await Task.Delay(500);
            if (Conn.IsConnected) return true;
            var stuck = Process.GetProcessesByName("CloudVault.Core");
            if (stuck.Length > 0)
            {
                if (MessageBox.Show("CloudVault's drive service is running but not answering.\n\nRestart it? Files not yet uploaded stay safe and upload after the restart.", "CloudVault", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return false;
                foreach (var p in stuck) { try { p.Kill(); p.WaitForExit(5000); } catch { } }
            }
        }
        var ok = CoreLauncher.Start();
        for (var i = 0; i < 30 && ok && !Conn.IsConnected; i++) await Task.Delay(500);
        if (!ok || !Conn.IsConnected)
            MessageBox.Show("CloudVault could not start the drive service.\n\nIf it keeps happening, open Task Manager, end any CloudVault.Core process, and try again. Details are in the log folder %LOCALAPPDATA%\\CloudVault\\logs.", "CloudVault", MessageBoxButton.OK, MessageBoxImage.Warning);
        return ok && Conn.IsConnected;
    }
}
