using System.Windows;
using System.Windows.Controls;
using CloudVault.Tray.Services;

namespace CloudVault.Tray.Pages;

public partial class OverviewPage : PageBase
{
    public OverviewPage() { InitializeComponent(); Cards.ItemsSource = State.Accounts; State.Updated += () => Dispatcher.BeginInvoke(Summarise); Summarise(); }

    private void Summarise()
    {
        var a = State.Accounts.ToList();
        EmptyCard.Visibility = a.Count == 0 && State.Connected ? Visibility.Visible : Visibility.Collapsed;
        CombinedCard.Visibility = a.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        Sub.Text = !State.Connected ? "CloudVault is not running." : State.Status is { } s ? $"{s.MountLetter} is ready  ·  {State.Tooltip.Replace("CloudVault — ", "")}" : "";
        if (a.Count > 0)
        {
            long lim = a.Sum(x => x.Info.QuotaLimit), use = a.Sum(x => x.Info.QuotaUsage);
            Combined.Text = $"{Fmt.Bytes(use)} used of {Fmt.Bytes(lim)}  ·  {Fmt.Bytes(Math.Max(0, lim - use))} free across {a.Count} accounts";
        }
    }

    public override async Task ReloadAsync()
    {
        Summarise(); await State.RefreshAsync(true);
        var c = await Get(x => x.GetCacheStatsAsync());
        if (c is null) { CacheText.Text = "Not available while CloudVault is not running."; CacheSub.Text = ""; return; }
        CacheText.Text = $"{Fmt.Bytes(c.UsedBytes)} used of {Fmt.Bytes(c.MaxBytes)} allowed  ·  {Fmt.Bytes(c.PinnedBytes)} kept offline";
        CacheSub.Text = $"{c.Directory}  ·  waiting to upload: {Fmt.Bytes(c.StagingBytes)}  ·  {Fmt.Bytes(c.FreeDiskBytes)} free on that disk";
    }

    private async void OnTogglePause(object sender, RoutedEventArgs e)
    {
        var id = (string)((FrameworkElement)sender).Tag; var vm = State.Accounts.First(x => x.AccountId == id);
        await Do(c => vm.Paused ? c.ResumeAccountAsync(id) : c.PauseAccountAsync(id)); await State.RefreshAsync(true);
    }
    private void OnGoAccounts(object sender, RoutedEventArgs e) => A.ShowDashboard("Accounts");
}
