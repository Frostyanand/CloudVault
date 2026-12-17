using System.Windows.Controls;
using CloudVault.Contracts;
using CloudVault.Tray.Services;

namespace CloudVault.Tray.Pages;

public partial class ActivityPage : PageBase
{
    private sealed record AllAccounts(string Label, string? AccountId);
    private bool _loading;
    public ActivityPage() => InitializeComponent();

    public override async Task ReloadAsync()
    {
        _loading = true;
        var sel = (AccountFilter.SelectedItem as AllAccounts)?.AccountId;
        var items = new List<AllAccounts> { new("All accounts", null) }; items.AddRange(State.Accounts.Select(a => new AllAccounts(a.Label, a.AccountId)));
        AccountFilter.ItemsSource = items; AccountFilter.SelectedItem = items.FirstOrDefault(i => i.AccountId == sel) ?? items[0];
        _loading = false;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        var id = (AccountFilter.SelectedItem as AllAccounts)?.AccountId;
        var page = await Get(c => c.GetHistoryAsync(id, 0, 300));
        List.ItemsSource = page?.Items.Select(h => new
        {
            When = Fmt.When(h.Timestamp),
            Kind = h.Kind switch { "UPLOAD_NEW" or "UPLOAD_UPDATE" => "Uploaded", "RENAME" => "Renamed", "MOVE" => "Moved", "TRASH" => "Deleted", "CREATE_FOLDER" => "New folder", "DELETE_FOREVER" => "Deleted forever", var k => k },
            Path = h.Path ?? "", Size = h.Bytes > 0 ? Fmt.Bytes(h.Bytes) : "",
            Result = h.Result switch { "DONE" => "Done", "FAILED" => "Failed", "CANCELLED" => "Cancelled", var r => r },
        }).ToList();
    }

    private async void OnFilter(object sender, SelectionChangedEventArgs e) { if (!_loading) await LoadAsync(); }
}
