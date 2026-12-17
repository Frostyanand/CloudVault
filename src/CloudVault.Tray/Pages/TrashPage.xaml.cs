using System.Windows;
using System.Windows.Controls;
using CloudVault.Contracts;
using CloudVault.Tray.Services;

namespace CloudVault.Tray.Pages;

public partial class TrashPage : PageBase
{
    private sealed record Row(string DriveId, string Name, string Size, string When);
    private string _ids = "";
    public TrashPage() => InitializeComponent();

    public override Task ReloadAsync()
    {
        var ids = string.Join(',', State.Accounts.Select(a => a.AccountId));
        if (ids == _ids) return Task.CompletedTask;   // replacing the list while the drop-down is open would close it
        _ids = ids;
        var sel = (AccountBox.SelectedItem as AccountVm)?.AccountId;
        AccountBox.ItemsSource = State.Accounts.ToList(); AccountBox.SelectedItem = State.Accounts.FirstOrDefault(a => a.AccountId == sel) ?? State.Accounts.FirstOrDefault();
        return Task.CompletedTask;
    }

    private async void OnShow(object? s, RoutedEventArgs? e)
    {
        if (AccountBox.SelectedItem is not AccountVm a) return;
        Msg.Text = "Loading...";
        var rows = new List<Row>(); string? token = null;
        try
        {
            do { var page = await Conn.QueryAsync(c => c.ListTrashAsync(a.AccountId, token)); rows.AddRange(page.Items.Select(t => new Row(t.DriveId, t.Name + (t.IsFolder ? "  (folder)" : ""), t.IsFolder ? "" : Fmt.Bytes(t.Size), t.TrashedTime is { } ts ? Fmt.When(ts) : ""))); token = page.NextPageToken; }
            while (token is not null && rows.Count < 500);
            Msg.Text = rows.Count == 0 ? "The Trash is empty." : $"{rows.Count} item(s){(token is not null ? " (showing the first 500)" : "")}";
        }
        catch (Exception ex) { Msg.Text = ex.Message; }
        List.ItemsSource = rows;
    }

    private void OnSel(object sender, SelectionChangedEventArgs e) { RestoreBtn.IsEnabled = ForeverBtn.IsEnabled = List.SelectedItems.Count > 0; }
    private List<string> Selected() => List.SelectedItems.Cast<Row>().Select(r => r.DriveId).ToList();

    private async void OnRestore(object sender, RoutedEventArgs e)
    {
        if (AccountBox.SelectedItem is not AccountVm a) return;
        foreach (var id in Selected()) if (!await Do(c => c.RestoreFromTrashAsync(a.AccountId, id))) return;
        OnShow(null, null);
    }

    private async void OnForever(object sender, RoutedEventArgs e)
    {
        if (AccountBox.SelectedItem is not AccountVm a) return;
        var ids = Selected();
        DeletePreview? prev;
        try { prev = await Conn.QueryAsync(c => c.PreviewDeleteForeverAsync(a.AccountId, ids)); } catch (Exception ex) { MessageBox.Show(ex.Message); return; }
        var names = string.Join("\n", prev.Names.Take(12).Select(n => "  • " + n)) + (prev.Names.Count > 12 ? $"\n  … and {prev.Names.Count - 12} more" : "");
        var r = MessageBox.Show($"Permanently delete {prev.Names.Count} item(s) ({Fmt.Bytes(prev.TotalBytes)}) from {a.Label}?\n\n{names}\n\nThis cannot be undone. Google cannot bring them back.", "Delete permanently", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (r != MessageBoxResult.Yes) return;
        if (await Do(c => c.DeleteForeverAsync(a.AccountId, ids, prev.Token))) OnShow(null, null);
    }
}
