using System.Diagnostics;
using System.IO;
using System.Windows;
using CloudVault.Contracts;
using CloudVault.Tray.Services;
using Microsoft.Win32;

namespace CloudVault.Tray.Pages;

public partial class ConflictsPage : PageBase
{
    private IReadOnlyList<ConflictInfo> _conflicts = []; private string _key = "\0";
    public ConflictsPage() => InitializeComponent();

    public override async Task ReloadAsync()
    {
        var c = await Get(x => x.GetConflictsAsync()); var r = await Get(x => x.GetRecoveredFilesAsync());
        var key = string.Join(',', (c ?? []).Select(x => x.ConflictId)) + "|" + string.Join(',', (r ?? []).Select(x => x.Path));
        if (key == _key) return;   // unchanged: keep the scroll position
        _key = key; _conflicts = c ?? [];
        Conflicts.ItemsSource = _conflicts.Select(x => new
        {
            Id = x.ConflictId, x.Path,
            Detail = (x.Reason switch { "REMOTE_CHANGED" => "Changed here and on Google at the same time.", "REMOTE_DELETED" => "You edited it, but it was deleted on Google.", "LOCAL_COPY_LOST" => "The local copy was lost; the Google version is shown.", var s => s })
                     + "  ·  " + Fmt.When(x.DetectedAt) + (x.ConflictCopyPath is null ? "" : $"\nYour copy: {x.ConflictCopyPath}"),
        }).ToList();
        NoConflicts.Visibility = _conflicts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Recovered.ItemsSource = (r ?? []).Select(f => new { f.Name, f.Path, Detail = $"{Fmt.Bytes(f.Bytes)}  ·  {Fmt.When(f.Modified)}" }).ToList();
        NoRecovered.Visibility = (r?.Count ?? 0) == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static long Id(object s) => (long)((FrameworkElement)s).Tag;
    private async void OnKeepBoth(object s, RoutedEventArgs e) { await Do(c => c.ResolveConflictAsync(Id(s), ConflictChoice.KeepBoth)); await ReloadAsync(); }
    private async void OnKeepTheirs(object s, RoutedEventArgs e) { if (Confirm("Keep the version on Google and move your copy to Drive's Trash?")) { await Do(c => c.ResolveConflictAsync(Id(s), ConflictChoice.KeepTheirs)); await ReloadAsync(); } }
    private async void OnKeepMine(object s, RoutedEventArgs e) { if (Confirm("Replace the file on Google with your copy and move the other version to Drive's Trash?")) { await Do(c => c.ResolveConflictAsync(Id(s), ConflictChoice.KeepMine)); await ReloadAsync(); } }
    private void OnOpenFolder(object s, RoutedEventArgs e)
    {
        var x = _conflicts.FirstOrDefault(c => c.ConflictId == Id(s)); var letter = State.Status?.MountLetter; if (x is null || letter is null) return;
        var dir = Path.GetDirectoryName(x.Path)?.Replace('/', '\\') ?? "";
        Process.Start(new ProcessStartInfo("explorer.exe", letter + dir) { UseShellExecute = true });
    }
    private static string P(object s) => (string)((FrameworkElement)s).Tag;
    private void OnOpenRecovered(object s, RoutedEventArgs e) => Process.Start(new ProcessStartInfo(P(s)) { UseShellExecute = true });
    private void OnSaveRecovered(object s, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { FileName = Path.GetFileName(P(s)) };
        if (dlg.ShowDialog() == true) File.Copy(P(s), dlg.FileName, true);
    }
    private async void OnDiscardRecovered(object s, RoutedEventArgs e)
    {
        if (!Confirm($"Delete the recovered file \"{Path.GetFileName(P(s))}\" from this PC? This cannot be undone.")) return;
        try { File.Delete(P(s)); } catch (IOException ex) { MessageBox.Show(ex.Message); }
        await ReloadAsync();
    }
}
