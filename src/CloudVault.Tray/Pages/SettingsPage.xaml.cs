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

    public override async Task ReloadAsync()
    {
        _loading = true;
        _cfg = await Get(c => c.GetSettingsAsync());
        if (_cfg is null) { Notice.Text = "Settings are available while CloudVault is running."; _loading = false; return; }
        Notice.Text = "";
        CacheDir.Text = _cfg.Cache.Directory; MinFree.Text = _cfg.Cache.MinFreeDiskGb.ToString("0.#");
        Letter.Text = _cfg.Mount.DriveLetter; LetterNow.Text = State.Status?.MountLetter is { } l ? $"currently {l}" : "";
        foreach (ComboBoxItem i in LeftClick.Items) if ((string)i.Tag == _cfg.Tray.LeftClick) LeftClick.SelectedItem = i;
        LeftClick.SelectedItem ??= LeftClick.Items[0];
        StartAtLogon.IsChecked = await Get<bool?>(async c => await c.GetStartAtLogonAsync()) ?? _cfg.Tray.StartAtLogon; Budget.Text = _cfg.Upload.DailyBudgetGb.ToString("0.#");
        foreach (ComboBoxItem i in LogLevel.Items) if ((string)i.Content == _cfg.Logging.Level) LogLevel.SelectedItem = i;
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
        var letter = Letter.Text.Trim().ToUpperInvariant(); if (letter.Length == 1) letter += ":";
        if (letter.Length != 2 || !char.IsLetter(letter[0]) || letter[1] != ':') { SaveMsg.Text = "Enter a drive letter such as Z:"; return; }
        _cfg.Cache.Directory = CacheDir.Text.Trim(); _cfg.Cache.MaxSizeGb = SizeSlider.Value; _cfg.Cache.MinFreeDiskGb = minFree;
        _cfg.Mount.DriveLetter = letter; _cfg.Tray.LeftClick = (string)((ComboBoxItem)LeftClick.SelectedItem).Tag; _cfg.Tray.StartAtLogon = StartAtLogon.IsChecked == true;
        _cfg.Upload.DailyBudgetGb = budget; _cfg.Logging.Level = (string)((ComboBoxItem)LogLevel.SelectedItem).Content;
        try
        {
            var r = await Conn.QueryAsync(c => c.UpdateSettingsAsync(_cfg));
            var logon = StartAtLogon.IsChecked == true; await Conn.CallAsync(c => c.SetStartAtLogonAsync(logon));
            SaveMsg.Text = r.RestartRequired ? "Saved. Some changes (drive letter, upload limits) apply after CloudVault restarts." : "Saved. Changes are active now.";
            if (r.Warnings.Count > 0) SaveMsg.Text += "  " + string.Join(" ", r.Warnings);
        }
        catch (Exception ex) { SaveMsg.Text = ex.Message; }
    }

    private async void OnLogs(object sender, RoutedEventArgs e) => await Do(c => c.OpenLogsFolderAsync());
    private async void OnDiag(object sender, RoutedEventArgs e)
    {
        try { var zip = await Conn.QueryAsync(c => c.ExportDiagnosticsAsync()); Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zip}\"") { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(ex.Message); }
    }
}
