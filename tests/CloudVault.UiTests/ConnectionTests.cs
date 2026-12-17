using System.Diagnostics;
using Xunit;

namespace CloudVault.UiTests;

[Collection("ui")]
public class ConnectionTests
{
    private static int[] CoreIds() => Process.GetProcessesByName("CloudVault.Core").Select(p => p.Id).ToArray();

    [OptInFact]
    public void After_a_Core_crash_the_tray_restarts_it_and_reconnects()
    {
        using var s = new CloudVaultSession();
        s.StartCore(); var w = s.StartTray(); s.WaitConnected(w);
        var before = CoreIds(); Assert.Single(before);
        foreach (var p in Process.GetProcessesByName("CloudVault.Core")) p.Kill();     // a crash; note that Core --stop is the installer's helper and also closes the tray
        // the tray's watchdog restarts Core within about 10 s; the tray must reconnect to the new one
        CloudVaultSession.Retry(() => { var now = CoreIds(); return now.Length == 1 && now[0] != before[0] ? now : null; }, 60, "a new Core process");
        s.WaitConnected(w, 60);
        Assert.NotNull(s.Find(w, "Nav"));
    }
}
