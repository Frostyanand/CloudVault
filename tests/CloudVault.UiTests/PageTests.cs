using FlaUI.Core.AutomationElements;
using Xunit;

namespace CloudVault.UiTests;

[Collection("ui")]
public class PageTests
{
    private static readonly string[] Pages = ["Overview", "Transfers", "Activity", "Offline files", "Conflicts & recovered", "Trash", "Accounts", "Settings"];

    [OptInFact]
    public void Every_page_opens_and_stays_alive_while_Core_keeps_sending_updates()
    {
        using var s = new CloudVaultSession();
        s.StartCore(); var w = s.StartTray(); s.WaitConnected(w);
        foreach (var p in Pages)
        {
            s.Go(w, p); Thread.Sleep(5000);                      // longer than the dashboard's refresh interval, so refreshes happen while we are on the page
            Assert.NotNull(s.TryFind(w, "Nav"));                  // the window still answers
            Assert.Null(s.TryFind(w, "BannerText") is { IsOffscreen: false } b && b.Name.Contains("not running") ? b : null);
        }
        Assert.False(File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudVault", "logs", "tray-errors.log")), "the tray logged an unexpected error");
    }

    [OptInFact]
    public void Settings_edits_survive_refreshes_and_save_correctly()
    {
        using var s = new CloudVaultSession();
        s.StartCore(); var w = s.StartTray(); s.WaitConnected(w);
        s.Go(w, "Settings");
        var budget = s.Find(w, "Budget").AsTextBox(); budget.Text = "123";
        var minFree = s.Find(w, "MinFree").AsTextBox(); minFree.Text = "12";
        Thread.Sleep(7000);                                       // several refresh cycles
        Assert.Equal("123", s.Find(w, "Budget").AsTextBox().Text);
        Assert.Equal("12", s.Find(w, "MinFree").AsTextBox().Text);
        s.Find(w, "SaveButton").AsButton().Invoke(); Thread.Sleep(1500);
        Assert.Contains("Saved", s.Find(w, "SaveMsg").Name);
        s.Go(w, "Overview"); s.Go(w, "Settings");
        Assert.Equal("123", s.Find(w, "Budget").AsTextBox().Text);
        Assert.Equal("12", s.Find(w, "MinFree").AsTextBox().Text);
    }

    [OptInFact]
    public void Settings_rejects_bad_values_with_a_clear_message()
    {
        using var s = new CloudVaultSession();
        s.StartCore(); var w = s.StartTray(); s.WaitConnected(w);
        s.Go(w, "Settings");
        s.Find(w, "Budget").AsTextBox().Text = "9999"; s.Find(w, "SaveButton").AsButton().Invoke(); Thread.Sleep(800);
        Assert.Contains("between 1 and 750", s.Find(w, "SaveMsg").Name);
        s.Find(w, "Budget").AsTextBox().Text = "740"; s.Find(w, "MinFree").AsTextBox().Text = "abc"; s.Find(w, "SaveButton").AsButton().Invoke(); Thread.Sleep(800);
        Assert.Contains("number", s.Find(w, "SaveMsg").Name);
        s.Find(w, "MinFree").AsTextBox().Text = "30"; s.Find(w, "DriveName").AsTextBox().Text = "bad:name"; s.Find(w, "SaveButton").AsButton().Invoke(); Thread.Sleep(800);
        Assert.Contains("cannot contain", s.Find(w, "SaveMsg").Name);
    }
}
