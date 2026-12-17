using System.Windows;
using System.Windows.Controls;
using CloudVault.Tray.Pages;
using CloudVault.Tray.Services;

namespace CloudVault.Tray.Views;

public partial class DashboardWindow : Window
{
    private readonly Dictionary<string, PageBase> _pages = new();
    private PageBase? _current;
    private readonly AppState _s = App.Current.State;
    private DateTime _lastReload = DateTime.MinValue;

    public DashboardWindow()
    {
        InitializeComponent();
        Logo.Source = IconFactory.For(TrayState.Synced);
        Version.Text = "Version " + typeof(DashboardWindow).Assembly.GetName().Version?.ToString(3);
        _s.Updated += OnState; Closed += (_, _) => _s.Updated -= OnState;
        App.Current.Conn.QueueChanged += _ => Dispatcher.BeginInvoke(ReloadSoon);
        App.Current.Conn.TransferProgress += (id, d, t, r) => Dispatcher.BeginInvoke(() => (_current as TransfersPage)?.Progress(id, d, t, r));
        App.Current.Updates.Changed += ShowUpdate; Closed += (_, _) => App.Current.Updates.Changed -= ShowUpdate; ShowUpdate();
        Nav.SelectedIndex = 0; OnState();
    }

    public void Navigate(string tag) { foreach (ListBoxItem i in Nav.Items) if ((string)i.Tag == tag) Nav.SelectedItem = i; }

    private PageBase Make(string tag) => tag switch
    {
        "Overview" => new OverviewPage(), "Transfers" => new TransfersPage(), "Activity" => new ActivityPage(), "Offline" => new OfflinePage(),
        "Conflicts" => new ConflictsPage(), "Trash" => new TrashPage(), "Accounts" => new AccountsPage(), _ => new SettingsPage(),
    };

    private async void OnNav(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedItem is not ListBoxItem it) return;
        var tag = (string)it.Tag;
        if (!_pages.TryGetValue(tag, out var p)) _pages[tag] = p = Make(tag);
        _current = p; Host.Content = p;
        await p.ReloadAsync();
    }

    private async void ReloadSoon()
    {
        if ((DateTime.UtcNow - _lastReload).TotalSeconds < 2 || _current is null || !_current.AutoRefresh) return;
        _lastReload = DateTime.UtcNow; await _current.ReloadAsync();
    }

    private void OnState()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(OnState); return; }
        if (!_s.Connected) { Banner.Visibility = Visibility.Visible; BannerText.Text = "CloudVault is not running. Your drive is unavailable until it starts."; BannerButton.Visibility = Visibility.Visible; }
        else if (_s.Status?.GlobalPaused == true) { Banner.Visibility = Visibility.Visible; BannerText.Text = "Sync is paused. Files already on the drive stay available."; BannerButton.Content = "Resume"; BannerButton.Visibility = Visibility.Visible; }
        else Banner.Visibility = Visibility.Collapsed;
        if (_s.Connected && BannerButton.Content as string == "Start CloudVault") BannerButton.Content = "Start CloudVault";
        ReloadSoon();
    }

    private void ShowUpdate()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(ShowUpdate); return; }
        var r = App.Current.Updates.Available;
        UpdateBar.Visibility = r is null ? Visibility.Collapsed : Visibility.Visible;
        if (r is not null) UpdateText.Text = $"CloudVault {r.Version} is available (you have {UpdateChecker.CurrentVersion}).";
    }

    private async void OnInstallUpdate(object sender, RoutedEventArgs e)
    {
        var r = App.Current.Updates.Available; if (r is null) return;
        if (MessageBox.Show($"Download and install CloudVault {r.Version}?\n\nThe download is checked against its published checksum first. CloudVault restarts during the update.", "Update", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var err = await App.Current.Updates.InstallAsync(r);
        if (err is not null) MessageBox.Show(err, "Update"); else await App.Current.ExitAsync();
    }

    private async void OnStartCore(object sender, RoutedEventArgs e)
    {
        if (_s.Connected && _s.Status?.GlobalPaused == true) { try { await App.Current.Conn.CallAsync(a => a.ResumeAllAsync()); } catch { } BannerButton.Content = "Start CloudVault"; }
        else await App.Current.StartCoreAsync();
    }
}
