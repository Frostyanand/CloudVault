using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using CloudVault.Contracts;
using CloudVault.Core.Domain.Config;
using CloudVault.Tray.Services;
using Microsoft.Win32;

namespace CloudVault.Tray.Pages;

public partial class SettingsPage : PageBase
{
    private CloudVaultConfig? _cfg; private bool _loading; private CacheLocationCheck? _check;
    public SettingsPage() => InitializeComponent();

    /// <summary>Settings load once (and again after a save or restart); a refresh in between would throw away what the user is typing.</summary>
    public override bool AutoRefresh => _cfg is null;

    public override async Task ReloadAsync()
    {
        _loading = true;
        _cfg = await Get(c => c.GetSettingsAsync());
        if (_cfg is null) { Notice.Text = "Settings are available while CloudVault is running."; _loading = false; return; }
        Notice.Text = "";
        CacheDir.Text = _cfg.Cache.Directory; MinFree.Text = _cfg.Cache.MinFreeDiskGb.ToString("0.#");
        DriveName.Text = _cfg.Mount.VolumeLabel;
        var mounted = State.Status?.MountLetter; var wanted = _cfg.Mount.DriveLetter;
        var taken = System.IO.DriveInfo.GetDrives().Select(d => d.Name[..2].ToUpperInvariant()).ToHashSet();
        Letter.Items.Clear();
        for (var ch = 'D'; ch <= 'Z'; ch++) { var l2 = $"{ch}:"; if (!taken.Contains(l2) || l2 == mounted) Letter.Items.Add(l2); }   // free letters plus the one CloudVault itself holds
        Letter.SelectedItem = Letter.Items.Contains(wanted) ? wanted : mounted is not null && Letter.Items.Contains(mounted) ? mounted : null;
        LetterNow.Text = mounted is { } l ? $"currently {l}" : "";
        foreach (ComboBoxItem i in LeftClick.Items) if ((string)i.Tag == _cfg.Tray.LeftClick) LeftClick.SelectedItem = i;
        LeftClick.SelectedItem ??= LeftClick.Items[0];
        StartAtLogon.IsChecked = await Get<bool?>(async c => await c.GetStartAtLogonAsync()) ?? _cfg.Tray.StartAtLogon; Budget.Text = _cfg.Upload.DailyBudgetGb.ToString("0.#");
        foreach (ComboBoxItem i in LogLevel.Items) if ((string)i.Content == _cfg.Logging.Level) LogLevel.SelectedItem = i;
        AutoUpdate.IsChecked = _cfg.Updates.AutoInstall; KeepUploads.IsChecked = _cfg.Cache.KeepFinishedUploads;
        UpConc.Text = _cfg.Api.UploadConcurrency.ToString(); Rps.Text = _cfg.Api.RequestsPerSecond.ToString("0.#"); Burst.Text = _cfg.Api.Burst.ToString();
        MetaConc.Text = _cfg.Api.MetadataConcurrency.ToString(); DownConc.Text = _cfg.Api.DownloadStreamsPerAccount.ToString(); FileStreams.Text = _cfg.Cache.StreamsPerFile.ToString();
        await CheckCache();
        SizeSlider.Value = Math.Min(SizeSlider.Maximum, _cfg.Cache.MaxSizeGb); SizeText.Text = $"{SizeSlider.Value:0} GB";
        _loading = false;
    }

    private async Task CheckCache()
    {
        _check = await Get(c => c.CheckCacheLocationAsync(CacheDir.Text.Trim()));
        if (_check is null) return;
        CacheCheck.Text = _check.Ok ? $"OK. {Fmt.Bytes(_check.FreeBytes)} free on that disk." : _check.Message;
        CacheCheck.Foreground = _check.Ok ? (System.Windows.Media.Brush)FindResource("MutedText") : System.Windows.Media.Brushes.OrangeRed;
        SizeSlider.Maximum = Math.Max(1, _check.MaxAllowedGb > 0 ? _check.MaxAllowedGb : 1000);
        SizeHelp.Text = _check.MaxAllowedGb > 0 ? $"Up to {_check.MaxAllowedGb} GB fits on that disk while keeping the reserved free space." : "";
    }

    private async void OnCacheDirChanged(object sender, RoutedEventArgs e) { if (!_loading) await CheckCache(); }

    private async void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose the cache folder", InitialDirectory = CacheDir.Text };
        if (dlg.ShowDialog() == true) { CacheDir.Text = dlg.FolderName; await CheckCache(); }
    }

    private void OnSize(object sender, RoutedPropertyChangedEventArgs<double> e) { if (SizeText is not null) SizeText.Text = $"{SizeSlider.Value:0} GB"; }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (_cfg is null) return;
        if (!double.TryParse(MinFree.Text, out var minFree) || minFree < 0) { SaveMsg.Text = "Reserved free space must be a number, 0 or higher."; return; }
        if (!double.TryParse(Budget.Text, out var budget) || budget < 1 || budget > 750) { SaveMsg.Text = "The daily upload limit must be between 1 and 750 GB (Google stops accepting uploads after 750 GB a day)."; return; }
        if (!TryInt(UpConc, 1, 16, out var upc)) { SaveMsg.Text = "Parallel uploads must be a whole number from 1 to 16."; return; }
        if (!double.TryParse(Rps.Text, out var rps) || rps < 1 || rps > 50) { SaveMsg.Text = "Requests per second must be a number from 1 to 50."; return; }
        if (!TryInt(Burst, 1, 100, out var burst)) { SaveMsg.Text = "Burst allowance must be a whole number from 1 to 100."; return; }
        if (!TryInt(MetaConc, 1, 32, out var mc)) { SaveMsg.Text = "Parallel folder requests must be a whole number from 1 to 32."; return; }
        if (!TryInt(DownConc, 1, 64, out var dc)) { SaveMsg.Text = "Parallel downloads must be a whole number from 1 to 64."; return; }
        if (!TryInt(FileStreams, 1, 16, out var fs)) { SaveMsg.Text = "Streams per large file must be a whole number from 1 to 16."; return; }
        var letter = Letter.SelectedItem as string ?? "";
        if (letter.Length != 2) { SaveMsg.Text = "Choose a drive letter."; return; }
        var name = DriveName.Text.Trim();
        if (name.Length == 0 || name.Length > 32 || name.IndexOfAny("\\/:*?\"<>|".ToCharArray()) >= 0) { SaveMsg.Text = "The drive name must be 1 to 32 characters and cannot contain \\ / : * ? \" < > |"; return; }
        _cfg.Mount.VolumeLabel = name;
        _cfg.Cache.Directory = CacheDir.Text.Trim(); _cfg.Cache.MaxSizeGb = SizeSlider.Value; _cfg.Cache.MinFreeDiskGb = minFree;
        _cfg.Mount.DriveLetter = letter; _cfg.Tray.LeftClick = (string)((ComboBoxItem)LeftClick.SelectedItem).Tag; _cfg.Tray.StartAtLogon = StartAtLogon.IsChecked == true;
        _cfg.Api.UploadConcurrency = upc; _cfg.Api.RequestsPerSecond = rps; _cfg.Api.Burst = burst; _cfg.Api.MetadataConcurrency = mc; _cfg.Api.DownloadStreamsPerAccount = dc;
        _cfg.Cache.StreamsPerFile = fs; _cfg.Updates.AutoInstall = AutoUpdate.IsChecked == true; _cfg.Cache.KeepFinishedUploads = KeepUploads.IsChecked == true;
        _cfg.Upload.DailyBudgetGb = budget; _cfg.Logging.Level = (string)((ComboBoxItem)LogLevel.SelectedItem).Content;
        try
        {
            var r = await Conn.QueryAsync(c => c.UpdateSettingsAsync(_cfg));
            var logon = StartAtLogon.IsChecked == true; await Conn.CallAsync(c => c.SetStartAtLogonAsync(logon));
            SaveMsg.Text = r.RestartRequired ? "Saved. Some changes (drive name, drive letter, speed settings) apply after CloudVault restarts." : "Saved. Changes are active now.";
            RestartBtn.Visibility = r.RestartRequired ? Visibility.Visible : Visibility.Collapsed;
            if (r.Warnings.Count > 0) SaveMsg.Text += "  " + string.Join(" ", r.Warnings);
        }
        catch (Exception ex) { SaveMsg.Text = ex.Message; }
    }

    private static bool TryInt(TextBox t, int min, int max, out int v) => int.TryParse(t.Text.Trim(), out v) && v >= min && v <= max;

    private void SetSpeed(int up, double rps, int burst, int meta, int down, int streams)
    {
        UpConc.Text = up.ToString(); Rps.Text = rps.ToString("0.#"); Burst.Text = burst.ToString(); MetaConc.Text = meta.ToString(); DownConc.Text = down.ToString(); FileStreams.Text = streams.ToString();
        SaveMsg.Text = "Values filled in. Click Save settings to keep them.";
    }
    private void OnBulkPreset(object sender, RoutedEventArgs e) => SetSpeed(12, 20, 20, 6, 8, 4);
    private void OnDefaultsPreset(object sender, RoutedEventArgs e) { var d = new CloudVaultConfig(); SetSpeed(d.Api.UploadConcurrency, d.Api.RequestsPerSecond, d.Api.Burst, d.Api.MetadataConcurrency, d.Api.DownloadStreamsPerAccount, d.Cache.StreamsPerFile); }

    private async void OnRestart(object sender, RoutedEventArgs e)
    {
        RestartBtn.IsEnabled = false; SaveMsg.Text = "Restarting CloudVault...";
        try
        {
            ((App)Application.Current).SuppressCoreWatchdog();
            await Conn.CallAsync(c => c.ExitCoreAsync());
            for (var i = 0; i < 40 && Conn.IsConnected; i++) await Task.Delay(500);
            await Task.Delay(1500);
            var ok = await ((App)Application.Current).StartCoreAsync();
            SaveMsg.Text = ok ? "CloudVault restarted." : "CloudVault could not be started again. Use the tray icon's Start CloudVault.";
            RestartBtn.Visibility = Visibility.Collapsed;
            await ReloadAsync();
        }
        catch (Exception ex) { SaveMsg.Text = ex.Message; }
        finally { RestartBtn.IsEnabled = true; }
    }

    private async void OnLogs(object sender, RoutedEventArgs e) => await Do(c => c.OpenLogsFolderAsync());
    private async void OnDiag(object sender, RoutedEventArgs e)
    {
        try { var zip = await Conn.QueryAsync(c => c.ExportDiagnosticsAsync()); Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zip}\"") { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(ex.Message); }
    }
}
