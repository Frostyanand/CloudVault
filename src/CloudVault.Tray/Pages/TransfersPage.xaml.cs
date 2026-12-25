using System.Collections.ObjectModel;
using System.Windows;
using CloudVault.Contracts;
using CloudVault.Tray.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CloudVault.Tray.Pages;

public sealed partial class QueueRow(QueueItem q) : ObservableObject
{
    public long OpId => q.OpId;
    public string State => q.State;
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
    private bool _limitsLoaded;
    public TransfersPage() { InitializeComponent(); Active.ItemsSource = _active; Failed.ItemsSource = _failed; }

    private const int ShownRows = 60;

    public override async Task ReloadAsync()
    {
        var a = await Get(c => c.GetQueueAsync(null, "active", 0, ShownRows)); var f = await Get(c => c.GetQueueAsync(null, "failed", 0, ShownRows));
        if (a is null || f is null) { Sub.Text = "Not available while CloudVault is not running."; return; }
        UiTrace.Time("transfers page", () =>
        {
            // only the rows that changed are touched: rebuilding every row on each refresh froze the window during big uploads (and jumped the scroll position)
            Sync(_active, a.Items); Sync(_failed, f.Items);
            NoActive.Visibility = _active.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            NoFailed.Visibility = _failed.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            var st = State.Status; Sub.Text = st is null ? "" : $"{a.Total} in the queue" + (a.Total > ShownRows ? $" (showing the newest {ShownRows})" : "") + (st.UploadBytesPerSec > 1 ? $"  ·  uploading {Fmt.Rate(st.UploadBytesPerSec)}" : "") + (st.DownloadBytesPerSec > 1 ? $"  ·  downloading {Fmt.Rate(st.DownloadBytesPerSec)}" : "");
        });
        var s = _limitsLoaded ? null : await Get(c => c.GetSettingsAsync());   // load once: refreshing would overwrite what the user is typing
        if (s is not null) { _limitsLoaded = true; UpLimit.Text = s.Bandwidth.UploadKBps.ToString(); DownLimit.Text = s.Bandwidth.DownloadKBps.ToString(); }
    }

    /// <summary>Brings the list in line with the new items by removing rows that are gone and adding new ones, in order, leaving the rest untouched.</summary>
    private static void Sync(ObservableCollection<QueueRow> rows, IReadOnlyList<QueueItem> items)
    {
        var wanted = items.ToDictionary(q => q.OpId);
        for (var i = rows.Count - 1; i >= 0; i--) if (!wanted.TryGetValue(rows[i].OpId, out var q) || rows[i].State != q.State) rows.RemoveAt(i);
        var have = rows.Select(r => r.OpId).ToHashSet();
        for (var i = 0; i < items.Count; i++)
            if (!have.Contains(items[i].OpId)) rows.Insert(Math.Min(i, rows.Count), new QueueRow(items[i]));
    }

    public void Progress(long opId, long done, long total, double rate)
    {
        if (total <= 0 || rate < 0) return;
        var row = _active.FirstOrDefault(r => r.OpId == opId); if (row is null) return;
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
