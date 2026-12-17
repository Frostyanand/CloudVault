using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudVault.Tray.Views;

namespace CloudVault.Tray;

/// <summary>Developer aid (--screenshots): renders each dashboard page and the flyout to PNG files so the UI can be reviewed without a person.</summary>
public static class Screenshots
{
    public static async Task RunAsync(App app)
    {
        var dir = Path.Combine(Path.GetTempPath(), "cv-shots"); Directory.CreateDirectory(dir);
        app.ShowDashboard(); await Task.Delay(1500);
        var w = app.Windows.OfType<DashboardWindow>().First();
        foreach (var tag in new[] { "Overview", "Transfers", "Activity", "Offline", "Conflicts", "Trash", "Accounts", "Settings" })
        {
            w.Navigate(tag); await Task.Delay(1800); Save(w, Path.Combine(dir, tag + ".png"));
        }
        app.ToggleFlyout(); await Task.Delay(800);
        var f = app.Windows.OfType<FlyoutWindow>().FirstOrDefault(); if (f is not null) { Save(f, Path.Combine(dir, "Flyout.png")); f.Close(); }
        File.WriteAllText(Path.Combine(dir, "done.txt"), "ok");
    }

    private static void Save(Window w, string path)
    {
        var rtb = new RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, PixelFormats.Pbgra32); rtb.Render(w);
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb)); using var fs = File.Create(path); enc.Save(fs);
    }
}
