using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows.Threading;
using CloudVault.Core.Domain.Startup;

namespace CloudVault.Tray.Services;

/// <summary>Once a day asks GitHub Releases whether a newer version exists (spec 21.3). With auto-install on (the default) it installs by itself, but only after CloudVault has been idle for a few minutes; every install verifies SHA-256 first.</summary>
public sealed class UpdateChecker
{
    private static readonly HttpClient Http = Create();
    private readonly AppState _state; private readonly CoreConnection _conn; private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromHours(24) };
    public ReleaseInfo? Available { get; private set; }
    public event Action? Changed;
    public static string CurrentVersion => typeof(UpdateChecker).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private static HttpClient Create()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("CloudVault-UpdateCheck");
        h.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return h;
    }

    public UpdateChecker(AppState state, CoreConnection conn)
    {
        _state = state; _conn = conn;
        _timer.Tick += async (_, _) => await CheckAsync();
        conn.Connected += async () => { await Task.Delay(5000); await CheckAsync(); };
        _timer.Start();
    }

    public async Task CheckAsync()
    {
        try
        {
            var cfg = await _conn.QueryAsync(a => a.GetSettingsAsync());
            if (!cfg.Updates.CheckDaily || string.IsNullOrWhiteSpace(cfg.Updates.Repository) || !cfg.Updates.Repository.Contains('/')) return;
            var json = await Http.GetStringAsync($"https://api.github.com/repos/{cfg.Updates.Repository.Trim()}/releases/latest");
            var rel = UpdateInfo.ParseRelease(json);
            Available = rel is not null && UpdateInfo.IsNewer(rel.Version, CurrentVersion) ? rel : null;
            Changed?.Invoke();
            if (Available is not null && cfg.Updates.AutoInstall) StartAutoInstall();
        }
        catch (Exception) { /* offline or rate limited: try again tomorrow */ }
    }

    private int _auto;
    private DateTime _retryAfter = DateTime.MinValue;

    /// <summary>Waits until CloudVault is idle, then installs quietly. One waiter at a time; a failed install is not retried for 6 hours.</summary>
    private void StartAutoInstall()
    {
        if (DateTime.UtcNow < _retryAfter || Interlocked.Exchange(ref _auto, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var gate = new UpdateGate();
                while (true)
                {
                    await Task.Delay(TimeSpan.FromMinutes(2));
                    var rel = Available; if (rel is null) return;
                    CloudVault.Contracts.CoreStatus st;
                    try { st = await _conn.QueryAsync(a => a.GetStatusAsync()); } catch (Exception) { gate.Reset(); continue; }
                    if (!gate.Observe(UpdateGate.IsIdle(st.OpsRunning, st.OpsQueued, st.Crawling, st.UploadBytesPerSec + st.DownloadBytesPerSec))) continue;
                    var err = await InstallAsync(rel, silent: true, stillIdle: async () =>
                    {
                        try { var n = await _conn.QueryAsync(a => a.GetStatusAsync()); return UpdateGate.IsIdle(n.OpsRunning, n.OpsQueued, n.Crawling, n.UploadBytesPerSec + n.DownloadBytesPerSec); }
                        catch (Exception) { return false; }
                    });
                    if (err == Busy) { gate.Reset(); continue; }
                    if (err is null) { await _state_ui(() => App.Current.ExitAsync()); return; }
                    _retryAfter = DateTime.UtcNow.AddHours(6); return;
                }
            }
            finally { Interlocked.Exchange(ref _auto, 0); }
        });
    }

    private static Task _state_ui(Func<Task> f) => App.Current.Dispatcher.InvokeAsync(f).Task.Unwrap();

    /// <summary>Downloads the installer, verifies its SHA-256 against the release's checksum file, then starts it. Returns an error message or null.</summary>
    private const string Busy = "busy";
    public async Task<string?> InstallAsync(ReleaseInfo rel, bool silent = false, Func<Task<bool>>? stillIdle = null)
    {
        try
        {
            if (rel.ChecksumUrl is null) return "This release has no checksum file, so it cannot be verified. Download it from the release page instead.";
            var dir = Path.Combine(Path.GetTempPath(), "CloudVaultUpdate"); Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, Path.GetFileName(new Uri(rel.InstallerUrl).LocalPath));
            await using (var s = await Http.GetStreamAsync(rel.InstallerUrl)) await using (var f = File.Create(file)) await s.CopyToAsync(f);
            var sums = await Http.GetStringAsync(rel.ChecksumUrl);
            var expected = UpdateInfo.FindChecksum(sums, Path.GetFileName(file));
            if (expected is null) { File.Delete(file); return "The checksum file does not list this installer. It was not run."; }
            string actual; await using (var f = File.OpenRead(file)) actual = Convert.ToHexString(await SHA256.HashDataAsync(f)).ToLowerInvariant();
            if (actual != expected) { File.Delete(file); return "The downloaded installer does not match its published checksum, so it was deleted and not run."; }
            if (stillIdle is not null && !await stillIdle()) return Busy;
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true, Arguments = silent ? "/quiet /norestart" : "" });
            return null;
        }
        catch (Exception e) { return "The update could not be downloaded: " + e.Message; }
    }
}
