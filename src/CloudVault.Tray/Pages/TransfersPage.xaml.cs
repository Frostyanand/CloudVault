using System.Collections.ObjectModel;
using System.Windows;
using CloudVault.Contracts;
using CloudVault.Tray.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CloudVault.Tray.Pages;

public sealed partial class QueueRow(QueueItem q) : ObservableObject
{
    public long OpId => q.OpId;
    public string Path => q.Path;
    public string Kind => q.Kind switch { "UPLOAD_NEW" or "UPLOAD_UPDATE" => "Upload", "RENAME" => "Rename", "MOVE" => "Move", "TRASH" => "Delete", "CREATE_FOLDER" => "New folder", "UNTRASH" => "Restore", var k => k };
    public string? Error => q.LastError ?? "It will be retried when you press Retry.";
    [ObservableProperty] public partial double Fraction { get; set; } = q.BytesTotal > 0 ? (double)q.BytesDone / q.BytesTotal : 0;
    [ObservableProperty] public partial string Speed { get; set; } = q.BytesTotal > 0 && q.State == "RUNNING" ? $"{Fmt.Bytes(q.BytesDone)} of {Fmt.Bytes(q.BytesTotal)}" : "";
    public string StateText => q.State switch { "RUNNING" => "Running", "PENDING" => "Waiting", "WAIT_RETRY" => "Will retry", "WAIT_BUDGET" => "Waiting for daily limit", "BLOCKED" => "Waiting for another step", var s => s };
    public Visibility BarVisible => q.State == "RUNNING" && q.BytesTotal > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CancelVisible => q.State == "RUNNING" ? Visibility.Collapsed : Visibility.Visible;
}

public partial class TransfersPage : PageBase
{
    private readonly ObservableCollection<QueueRow> _active = [], _failed = [];
    private string _signature = ""; private bool _limitsLoaded;
    public TransfersPage() { InitializeComponent(); Active.ItemsSource = _active; Failed.ItemsSource = _failed; }

    public override async Task ReloadAsync()
    {
        var a = await Get(c => c.GetQueueAsync(null, "active", 0, 200)); var f = await Get(c => c.GetQueueAsync(null, "failed", 0, 200));
        if (a is null || f is null) { Sub.Text = "Not available while CloudVault is not running."; return; }
        // rebuilding the lists on every refresh would jump the scroll position back to the top, so only do it when they changed
        var sig = string.Join(',', a.Items.Select(q => $"{q.OpId}:{q.State}")) + "|" + string.Join(',', f.Items.Select(q => $"{q.OpId}:{q.State}"));
        if (sig != _signature) { _signature = sig; _active.Clear(); foreach (var q in a.Items) _active.Add(new QueueRow(q)); _failed.Clear(); foreach (var q in f.Items) _failed.Add(new QueueRow(q)); }
        NoActive.Visibility = _active.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoFailed.Visibility = _failed.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var st = State.Status; Sub.Text = st is null ? "" : $"{a.Total} in the queue" + (st.UploadBytesPerSec > 1 ? $"  ·  uploading {Fmt.Rate(st.UploadBytesPerSec)}" : "") + (st.DownloadBytesPerSec > 1 ? $"  ·  downloading {Fmt.Rate(st.DownloadBytesPerSec)}" : "");
        var s = _limitsLoaded ? null : await Get(c => c.GetSettingsAsync());   // load once: refreshing would overwrite what the user is typing
        if (s is not null) { _limitsLoaded = true; UpLimit.Text = s.Bandwidth.UploadKBps.ToString(); DownLimit.Text = s.Bandwidth.DownloadKBps.ToString(); }
    }

    public void Progress(long opId, long done, long total, double rate)
    {
        var row = _active.FirstOrDefault(r => r.OpId == opId); if (row is null || total <= 0) return;
        row.Fraction = (double)done / total;
        var eta = rate > 1 ? $"  ·  {Fmt.Duration((long)((total - done) / rate))} left" : "";
        row.Speed = $"{Fmt.Bytes(done)} of {Fmt.Bytes(total)}  {Fmt.Rate(rate)}{eta}";
    }

    private async void OnRetry(object sender, RoutedEventArgs e) { await Do(c => c.RetryOperationAsync((long)((FrameworkElement)sender).Tag)); await ReloadAsync(); }
    private async void OnCancel(object sender, RoutedEventArgs e) { await Do(c => c.CancelOperationAsync((long)((FrameworkElement)sender).Tag)); await ReloadAsync(); }

    private async void OnSaveLimits(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(UpLimit.Text, out var up) || !int.TryParse(DownLimit.Text, out var down) || up < 0 || down < 0) { MessageBox.Show("Enter whole numbers, 0 or higher."); return; }
        var s = await Get(c => c.GetSettingsAsync()); if (s is null) return;
        s.Bandwidth.UploadKBps = up; s.Bandwidth.DownloadKBps = down;
        if (await Do(c => c.UpdateSettingsAsync(s))) Sub.Text += "  ·  Limits saved.";
    }
}
