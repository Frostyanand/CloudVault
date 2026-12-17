using FlaUI.Core.AutomationElements;
using Xunit;

namespace CloudVault.UiTests;

[Collection("ui")]
public class SettingsTests
{
    [OptInFact]
    public void Changing_the_drive_name_then_restarting_brings_the_drive_back()
    {
        using var s = new CloudVaultSession();
        s.StartCore(); var w = s.StartTray(); s.WaitConnected(w);
        s.Go(w, "Settings");
        var name = s.Find(w, "DriveName").AsTextBox(); var original = name.Text;
        try
        {
            name.Text = "CV " + Random.Shared.Next(1000, 9999);
            s.Find(w, "SaveButton").AsButton().Invoke(); Thread.Sleep(1500);
            var restart = s.Find(w, "RestartBtn", 10).AsButton();
            restart.Invoke();
            string? dialog = null;
            var msg = CloudVaultSession.Retry(() =>
            {
                dialog ??= s.DismissDialog(w, "OK", 1);
                var t = s.Find(w, "SaveMsg").Name; return t.Contains("restarted") || t.Contains("could not") ? t : null;
            }, 90, "restart result");
            Assert.True(dialog is null, "The app showed an error dialog during restart: " + dialog);
            Assert.Contains("restarted", msg);
            s.WaitConnected(w);
        }
        finally
        {
            try { s.Go(w, "Settings"); var n = s.Find(w, "DriveName").AsTextBox(); n.Text = original; s.Find(w, "SaveButton").AsButton().Invoke(); Thread.Sleep(1000); } catch { }
        }
    }
}
