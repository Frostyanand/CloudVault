using System.Windows;
using System.Windows.Controls;
using CloudVault.Contracts;
using H.NotifyIcon;
using H.NotifyIcon.Core;

namespace CloudVault.Tray.Services;

/// <summary>The notification-area icon: state icon, tooltip, click behaviour and right-click menu (spec 20.1).</summary>
public sealed class TrayController : IDisposable
{
    private readonly App _app;
    private readonly TaskbarIcon _icon;
    private string _leftClick = "openFlyout";

    public TrayController(App app)
    {
        _app = app;
        _icon = new TaskbarIcon { Icon = IconFactory.IconFor(TrayState.Disconnected), ToolTipText = "CloudVault", NoLeftClickDelay = true, MenuActivation = PopupActivationMode.RightClick };
        _icon.TrayLeftMouseUp += (_, _) => OnLeftClick();
        _icon.TrayMouseDoubleClick += (_, _) => _app.ShowDashboard();
        _icon.TrayRightMouseUp += (_, _) => BuildMenu();
        app.State.Updated += () => app.Dispatcher.Invoke(Refresh);
        app.Conn.Connected += async () => { try { var s = await app.Conn.QueryAsync(a => a.GetSettingsAsync()); _leftClick = s.Tray.LeftClick; } catch { } };
    }

    public void Show() { _icon.ForceCreate(); BuildMenu(); }

    private TrayState? _shownState; private string? _shownTip; private string? _menuKey;

    /// <summary>
    /// Runs on every status refresh. Each change of the icon, tooltip or menu is a call to Explorer that the UI thread waits for, so only what really changed is sent
    /// (it used to rebuild the icon and the whole menu every 2 seconds, which froze the window whenever Explorer was busy).
    /// </summary>
    private void Refresh() => UiTrace.Time("tray refresh", () =>
    {
        var st = _app.State;
        if (_shownState != st.State) { _icon.Icon = IconFactory.IconFor(st.State); _shownState = st.State; }
        if (_shownTip != st.Tooltip) { _icon.ToolTipText = st.Tooltip; _shownTip = st.Tooltip; }
        // the right-click menu must match the current state (Start vs Pause, account list), not the state at startup
        var key = $"{st.Connected}|{st.Status?.GlobalPaused}|{st.Status?.MountLetter}|" + string.Join(';', st.Accounts.Select(a => $"{a.AccountId}{a.Paused}{a.StateText}"));
        if (_menuKey != key) { _menuKey = key; BuildMenu(); }
    });

    private async void OnLeftClick()
    {
        if (_app.State.State == TrayState.Disconnected) { await _app.StartCoreAsync(); return; }
        if (_leftClick == "togglePause")
        {
            var paused = _app.State.Status?.GlobalPaused == true;
            try { await _app.Conn.CallAsync(a => paused ? a.ResumeAllAsync() : a.PauseAllAsync()); Toast(new NotificationInfo("info", paused ? "Sync resumed" : "Sync paused", "", null)); } catch { }
            return;
        }
        _app.ToggleFlyout();
    }

    private void BuildMenu()
    {
        var s = _app.State; var m = new ContextMenu();
        MenuItem Item(string text, Action act, bool enabled = true) { var i = new MenuItem { Header = text, IsEnabled = enabled }; i.Click += (_, _) => act(); return i; }
        var connected = s.Connected;
        if (!connected) m.Items.Add(Item("Start CloudVault", async () => await _app.StartCoreAsync()));
        else
        {
            var paused = s.Status?.GlobalPaused == true;
            m.Items.Add(Item(paused ? "Resume sync" : "Pause sync", async () => { try { await _app.Conn.CallAsync(a => paused ? a.ResumeAllAsync() : a.PauseAllAsync()); } catch { } }));
            m.Items.Add(Item($"Open {s.Status?.MountLetter}", _app.OpenDrive));
        }
        m.Items.Add(Item("Open dashboard", () => _app.ShowDashboard()));
        if (connected && s.Accounts.Count > 0)
        {
            m.Items.Add(new Separator());
            foreach (var a in s.Accounts)
            {
                var sub = new MenuItem { Header = $"{a.Label} — {a.StateText}" };
                sub.Items.Add(Item(a.Paused ? "Resume" : "Pause", async () => { try { await _app.Conn.CallAsync(c => a.Paused ? c.ResumeAccountAsync(a.AccountId) : c.PauseAccountAsync(a.AccountId)); } catch { } }));
                sub.Items.Add(Item("Sync now", async () => { try { await _app.Conn.CallAsync(c => c.SyncNowAsync(a.AccountId)); } catch { } }));
                if (a.NeedsSignIn) sub.Items.Add(Item("Sign in again", async () => { try { await _app.Conn.CallAsync(c => c.ReauthenticateAsync(a.AccountId), TimeSpan.FromMinutes(6)); } catch { } }));
                m.Items.Add(sub);
            }
        }
        m.Items.Add(new Separator());
        m.Items.Add(Item("Settings", () => _app.ShowDashboard("Settings")));
        m.Items.Add(Item("Exit CloudVault", async () => await _app.ExitAsync()));
        _icon.ContextMenu = m;
    }

    public void Toast(NotificationInfo n)
    {
        // Windows toast (respects Focus Assist); the tray balloon is only the fallback if toasts are unavailable.
        try
        {
            var b = new Microsoft.Toolkit.Uwp.Notifications.ToastContentBuilder().AddText(n.Title);
            if (!string.IsNullOrEmpty(n.Body)) b.AddText(n.Body);
            b.Show();
            return;
        }
        catch { }
        var icon = n.Level switch { "warning" => NotificationIcon.Warning, "error" => NotificationIcon.Error, _ => NotificationIcon.Info };
        try { _icon.ShowNotification(n.Title, n.Body, icon); } catch { }
    }

    public void Dispose() => _icon.Dispose();
}
