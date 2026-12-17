using System.Windows;
using System.Windows.Threading;
using CloudVault.Tray.Services;

namespace CloudVault.Tray.Views;

public partial class AddAccountDialog : Window
{
    private readonly string _flow; private readonly DispatcherTimer _t = new() { Interval = TimeSpan.FromMilliseconds(700) };
    public AddAccountDialog(string flow)
    {
        InitializeComponent(); _flow = flow; Stage.Text = "Your browser opens so you can sign in with Google...";
        _t.Tick += async (_, _) => await Poll(); _t.Start(); Closed += (_, _) => _t.Stop();
    }

    private async Task Poll()
    {
        try
        {
            var p = await App.Current.Conn.QueryAsync(c => c.GetAddAccountProgressAsync(_flow));
            Stage.Text = p.Stage; Detail.Text = p.Email is null ? "" : p.Email + (p.Items > 0 ? $"  ·  {p.Items:N0} items indexed" : "");
            if (!p.Done) return;
            _t.Stop(); Bar.IsIndeterminate = false; Bar.Value = p.Error is null ? 100 : 0;
            if (p.Error is null) { Stage.Text = "Account added"; Detail.Text = $"{p.Email} is connected. Its folder is now on the drive."; Cancel.Content = "Done"; Cancel.IsDefault = true; }
            else { Stage.Text = "That did not work."; Detail.Text = p.Error; Cancel.Content = "Close"; }
        }
        catch (Exception ex) { _t.Stop(); Stage.Text = "Lost contact with CloudVault."; Detail.Text = ex.Message; Cancel.Content = "Close"; }
    }

    private async void OnCancel(object sender, RoutedEventArgs e)
    {
        if ((string?)Cancel.Content == "Cancel") { try { await App.Current.Conn.CallAsync(c => c.CancelAddAccountAsync(_flow)); } catch { } }
        Close();
    }
}
