using System.Windows;
using CloudVault.Tray.Services;
using CloudVault.Tray.Views;
using Microsoft.Win32;

namespace CloudVault.Tray.Pages;

public partial class AccountsPage : PageBase
{
    public AccountsPage() { InitializeComponent(); List.ItemsSource = State.Accounts; }

    public override async Task ReloadAsync()
    {
        var o = await Get(c => c.GetSignInOptionsAsync());
        AddBtn.IsEnabled = o?.BuiltInAvailable == true; AddOwnBtn.IsEnabled = o?.OwnClientImported == true;
        ClientNote.Text = o is null ? "CloudVault is not running."
            : o.BuiltInAvailable ? "\"Continue with Google\" uses CloudVault's shared Google sign-in. Google limits it to 100 people while it is unverified; if it says it is full, import your own OAuth client (Advanced) and use \"Add account with my own client\"."
            : o.OwnClientImported ? "This version has no shared Google sign-in. Use \"Add account with my own client\"."
            : "To add accounts, first import the OAuth client file (client_secret_….json) you downloaded from Google Cloud. It is stored encrypted on this PC.";
        await State.RefreshAsync(true);
    }

    private async void OnImport(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Choose the Google OAuth client file", Filter = "JSON files (*.json)|*.json" };
        if (dlg.ShowDialog() != true) return;
        if (await Do(c => c.ImportOAuthClientAsync(dlg.FileName), "That file cannot be used"))
            MessageBox.Show("Imported. You can now delete the downloaded file; CloudVault keeps its own encrypted copy.", "CloudVault");
        await ReloadAsync();
    }

    private async void OnAdd(object sender, RoutedEventArgs e) => await AddAsync("builtin");
    private async void OnAddOwn(object sender, RoutedEventArgs e) => await AddAsync("own");

    private async Task AddAsync(string client)
    {
        string? flow;
        try { flow = await Conn.QueryAsync(c => c.BeginAddAccountAsync(client)); } catch (Exception ex) { MessageBox.Show(ex.Message); return; }
        new AddAccountDialog(flow) { Owner = Window.GetWindow(this) }.ShowDialog();
        await ReloadAsync();
    }

    private string? AccountOf(string path)
    {
        var letter = State.Status?.MountLetter; if (letter is null || !path.StartsWith(letter, StringComparison.OrdinalIgnoreCase)) return null;
        var first = path[letter.Length..].Trim('\\').Split('\\')[0];
        return State.Accounts.FirstOrDefault(a => string.Equals(a.Label, first, StringComparison.OrdinalIgnoreCase))?.AccountId;
    }

    private async void OnMoveFolder(object sender, RoutedEventArgs e)
    {
        var letter = State.Status?.MountLetter; if (letter is null) return;
        var src = new OpenFolderDialog { Title = "Choose the folder to move", InitialDirectory = letter + "\\" };
        if (src.ShowDialog() != true) return;
        await MoveAsync([src.FolderName]);
    }

    private async void OnMoveFiles(object sender, RoutedEventArgs e)
    {
        var letter = State.Status?.MountLetter; if (letter is null) return;
        var src = new OpenFileDialog { Title = "Choose the files to move", InitialDirectory = letter + "\\", Multiselect = true };
        if (src.ShowDialog() != true) return;
        await MoveAsync(src.FileNames);
    }

    private async Task MoveAsync(string[] sources)
    {
        var letter = State.Status!.MountLetter!;
        var fromAccounts = sources.Select(AccountOf).Distinct().ToList();
        if (fromAccounts.Count != 1 || fromAccounts[0] is null) { MessageBox.Show($"Choose items from one account on the CloudVault drive ({letter}).", "Move to account"); return; }
        var dst = new OpenFolderDialog { Title = "Choose the destination folder in the other account", InitialDirectory = letter + "\\" };
        if (dst.ShowDialog() != true) return;
        var toAccount = AccountOf(dst.FolderName);
        if (toAccount is null) { MessageBox.Show($"Choose a folder on the CloudVault drive ({letter}).", "Move to account"); return; }
        if (toAccount == fromAccounts[0]) { MessageBox.Show("That folder is in the same account. Move it inside the drive in Explorer instead.", "Move to account"); return; }
        var from = State.Accounts.First(a => a.AccountId == fromAccounts[0]).Label; var to = State.Accounts.First(a => a.AccountId == toAccount).Label;
        if (!Confirm($"Move {sources.Length} item(s) from {from} to {to}?\n\nDestination: {dst.FolderName}\n\nEach file is copied and checked first. The originals go to {from}'s Trash only after their copy is safely uploaded.", "Move to account")) return;
        try
        {
            var r = await Conn.QueryAsync(c => c.MoveToAccountAsync(sources, toAccount, dst.FolderName));
            var msg = $"Queued {r.Files} file(s) ({Fmt.Bytes(r.Bytes)}). Watch progress on the Transfers page.";
            if (r.Skipped > 0) msg += $"\n\n{r.Skipped} item(s) cannot be copied as files (Google Docs or shortcuts) and were left where they are:\n" + string.Join("\n", r.SkippedNames.Take(8));
            MessageBox.Show(msg, "Move to account");
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Move to account"); }
    }

    private async void OnReauth(object sender, RoutedEventArgs e)
    {
        var id = (string)((FrameworkElement)sender).Tag;
        MessageBox.Show("Your browser will open so you can sign in with Google again.", "CloudVault");
        await Do(c => c.ReauthenticateAsync(id), timeout: TimeSpan.FromMinutes(6));
    }

    private async void OnRename(object sender, RoutedEventArgs e)
    {
        var id = (string)((FrameworkElement)sender).Tag; var vm = State.Accounts.First(a => a.AccountId == id);
        var name = TextPrompt.Ask(Window.GetWindow(this), "Rename account", "This is the folder name on the drive:", vm.Label);
        if (name is null || name == vm.Label) return;
        await Do(c => c.RenameAccountLabelAsync(id, name), "Cannot rename"); await State.RefreshAsync(true);
    }

    private async void OnDisconnect(object sender, RoutedEventArgs e)
    {
        var id = (string)((FrameworkElement)sender).Tag;
        var pre = await Get(c => c.PreviewDisconnectAsync(id)); if (pre is null) return;
        var discard = false;
        if (pre.UnsentFiles > 0)
        {
            var list = string.Join("\n", pre.UnsentNames.Take(10).Select(n => "  • " + n));
            var r = MessageBox.Show($"{pre.UnsentFiles} file(s) ({Fmt.Bytes(pre.UnsentBytes)}) have not finished uploading to {pre.Label}:\n\n{list}\n\nDisconnecting now will lose these changes. Disconnect anyway?", "Unsent changes", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (r != MessageBoxResult.Yes) return; discard = true;
        }
        else if (!Confirm($"Disconnect {pre.Label}?\n\nIts folder disappears from the drive and {Fmt.Bytes(pre.CachedBytes)} of cached files are removed from this PC. Your files on Google Drive are not touched.", "Disconnect account")) return;
        await Do(c => c.DisconnectAsync(id, discard), "Cannot disconnect"); await State.RefreshAsync(true);
    }
}
