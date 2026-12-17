using System.Windows;

namespace CloudVault.Tray.Services;

/// <summary>One-shot command line verbs started by Explorer's right-click menu: --pin, --unpin, --free "path". Runs without the tray UI.</summary>
public static class ShellCommand
{
    public static readonly string[] Switches = ["--pin", "--unpin", "--free"];

    public static async Task<int> RunAsync(string verb, string path)
    {
        using var conn = new CoreConnection(); conn.Start();
        for (var i = 0; i < 50 && !conn.IsConnected; i++) await Task.Delay(100);
        if (!conn.IsConnected) { MessageBox.Show("CloudVault is not running. Start it from the Start menu first.", "CloudVault"); return 1; }
        try
        {
            switch (verb)
            {
                case "--pin":
                    var prev = await conn.QueryAsync(a => a.PreviewPinAsync(path));
                    if (!prev.Allowed) { MessageBox.Show($"{prev.Message}\n\nNeeded: {Fmt.Bytes(prev.BytesToDownload)}. Available: {Fmt.Bytes(prev.FreeBytesAvailable)}.", "Not enough space"); return 2; }
                    if (prev.BytesToDownload > 1L << 30 &&
                        MessageBox.Show($"Keep \"{System.IO.Path.GetFileName(path.TrimEnd('\\'))}\" on this PC?\n\n{Fmt.Bytes(prev.BytesToDownload)} has to be downloaded.", "Always keep on this PC", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return 0;
                    await conn.CallAsync(a => a.PinAsync(path)); return 0;
                case "--unpin": await conn.CallAsync(a => a.UnpinAsync(path)); return 0;
                case "--free": await conn.CallAsync(a => a.FreeUpSpaceAsync(path)); return 0;
            }
            return 0;
        }
        catch (Exception e) { MessageBox.Show(e.Message, "CloudVault"); return 3; }
    }
}
