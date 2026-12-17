using System.IO;
using System.Windows;
using CloudVault.Tray.Services;
using Microsoft.Win32;

namespace CloudVault.Tray.Pages;

public partial class OfflinePage : PageBase
{
    public OfflinePage() => InitializeComponent();

    public override async Task ReloadAsync()
    {
        var pins = await Get(c => c.GetPinsAsync());
        if (pins is null) { Empty.Text = "Not available while CloudVault is not running."; Empty.Visibility = Visibility.Visible; Pins.ItemsSource = null; return; }
        Pins.ItemsSource = pins.Select(p => new
        {
            p.Path, Fraction = p.BytesTotal == 0 ? 1.0 : (double)p.BytesCached / p.BytesTotal,
            Detail = (p.Recursive ? "Folder  ·  " : "File  ·  ") + (p.BytesCached >= p.BytesTotal ? $"{Fmt.Bytes(p.BytesTotal)} ready offline" : $"{Fmt.Bytes(p.BytesCached)} of {Fmt.Bytes(p.BytesTotal)} downloaded"),
        }).ToList();
        Empty.Text = "Nothing is pinned. Choose a folder with the button above."; Empty.Visibility = pins.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnPin(object sender, RoutedEventArgs e)
    {
        var letter = State.Status?.MountLetter; if (letter is null) return;
        var dlg = new OpenFolderDialog { Title = "Choose a folder on the CloudVault drive to keep offline", InitialDirectory = letter + "\\" };
        if (dlg.ShowDialog() != true) return;
        var path = dlg.FolderName;
        if (!path.StartsWith(letter, StringComparison.OrdinalIgnoreCase)) { MessageBox.Show($"Choose a folder on the CloudVault drive ({letter})."); return; }
        var prev = await Get(c => c.PreviewPinAsync(path));
        if (prev is null) { MessageBox.Show("Could not check that folder."); return; }
        if (!prev.Allowed) { MessageBox.Show($"{prev.Message}\n\nNeeded: {Fmt.Bytes(prev.BytesToDownload)}. Available: {Fmt.Bytes(prev.FreeBytesAvailable)}.", "Not enough space"); return; }
        if (!Confirm($"Keep \"{Path.GetFileName(path.TrimEnd('\\'))}\" offline?\n\n{Fmt.Bytes(prev.BytesToDownload)} still has to be downloaded.", "Keep offline")) return;
        await Do(c => c.PinAsync(path)); await ReloadAsync();
    }

    private async void OnUnpin(object sender, RoutedEventArgs e)
    {
        var path = (string)((FrameworkElement)sender).Tag;
        await Do(c => c.UnpinAsync(path)); await ReloadAsync();
    }
}
