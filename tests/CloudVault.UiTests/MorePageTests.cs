using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using Xunit;

namespace CloudVault.UiTests;

[Collection("ui")]
public class MorePageTests
{
    [OptInFact]
    public void Transfer_limits_survive_refreshes_and_are_saved()
    {
        using var s = new CloudVaultSession();
        s.StartCore(); var w = s.StartTray(); s.WaitConnected(w);
        s.Go(w, "Transfers");
        var up = s.Find(w, "UpLimit").AsTextBox(); up.Text = "512";
        Thread.Sleep(7000);
        Assert.Equal("512", s.Find(w, "UpLimit").AsTextBox().Text);
        s.FindText(w, "Save").AsButton().Invoke(); Thread.Sleep(1200);
        s.Go(w, "Overview"); s.Go(w, "Transfers");
        Assert.Equal("512", s.Find(w, "UpLimit").AsTextBox().Text);
        s.Find(w, "UpLimit").AsTextBox().Text = "0"; s.FindText(w, "Save").AsButton().Invoke(); Thread.Sleep(800);
    }

    [OptInFact]
    public void Cache_folder_and_size_are_saved_and_a_bad_folder_is_refused()
    {
        using var s = new CloudVaultSession();
        s.StartCore(); var w = s.StartTray(); s.WaitConnected(w);
        s.Go(w, "Settings");
        var dir = Path.Combine(Path.GetTempPath(), "cv-ui-cache-" + Random.Shared.Next(1000, 9999));
        try
        {
            // a folder on a drive that does not exist is refused with a message and nothing is changed
            var box = s.Find(w, "CacheDir").AsTextBox(); box.Text = @"Q:\no\such\place"; s.Find(w, "MinFree").Focus(); Thread.Sleep(1500);
            Assert.False(s.Find(w, "CacheCheck").Name.StartsWith("OK"), "a missing drive must not be accepted: " + s.Find(w, "CacheCheck").Name);

            box.Text = dir; s.Find(w, "MinFree").Focus(); Thread.Sleep(1500);
            Assert.StartsWith("OK", s.Find(w, "CacheCheck").Name);
            var slider = s.Find(w, "SizeSlider").AsSlider(); slider.Value = 7;
            Thread.Sleep(6000);                                                  // a refresh must not undo either edit
            Assert.Equal(dir, s.Find(w, "CacheDir").AsTextBox().Text); Assert.Equal(7, s.Find(w, "SizeSlider").AsSlider().Value);
            s.Find(w, "SaveButton").AsButton().Invoke(); Thread.Sleep(1500);
            Assert.Contains("Saved", s.Find(w, "SaveMsg").Name);
            s.Go(w, "Overview"); s.Go(w, "Settings");
            Assert.Equal(dir, s.Find(w, "CacheDir").AsTextBox().Text); Assert.Equal(7, s.Find(w, "SizeSlider").AsSlider().Value);
        }
        finally { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { } }
    }

    [OptInFact]
    public void The_drive_letter_list_never_offers_a_letter_that_is_in_use()
    {
        using var s = new CloudVaultSession();
        s.StartCore(); var w = s.StartTray(); s.WaitConnected(w);
        s.Go(w, "Settings");
        var combo = s.Find(w, "Letter").AsComboBox(); combo.Expand(); Thread.Sleep(500);
        var offered = combo.Items.Select(i => i.Text.Trim()).ToList(); combo.Collapse();
        var taken = DriveInfo.GetDrives().Select(d => d.Name[..2].ToUpperInvariant()).ToHashSet();
        var mounted = s.Find(w, "LetterNow").Name.Replace("currently", "").Trim();
        Assert.NotEmpty(offered);
        Assert.All(offered, l => Assert.True(!taken.Contains(l.ToUpperInvariant()) || l.Equals(mounted, StringComparison.OrdinalIgnoreCase), $"{l} is in use by something else"));
    }

    [OptInFact]
    public void Accounts_page_dialogs_can_be_cancelled_without_changing_anything()
    {
        using var s = new CloudVaultSession();
        s.StartCore(); var w = s.StartTray(); s.WaitConnected(w);
        s.Go(w, "Accounts"); Thread.Sleep(1000);
        Assert.True(s.Find(w, "AddBtn").AsButton().IsEnabled);
        var before = w.FindAllDescendants(c => c.ByName("Rename")).Length;
        Assert.True(before >= 1, "expected at least one account row");
        w.FindFirstDescendant(c => c.ByName("Rename")).AsButton().Invoke();
        var dlg = CloudVaultSession.Retry(() => w.ModalWindows.FirstOrDefault(), 5, "the rename box");
        dlg.FindFirstDescendant(c => c.ByName("Cancel"))?.AsButton().Invoke(); Thread.Sleep(500);
        w.FindFirstDescendant(c => c.ByName("Disconnect")).AsButton().Invoke();
        var text = s.DismissDialog(w, "No", 5); Assert.NotNull(text); Assert.Contains("Disconnect", text);
        Thread.Sleep(500);
        Assert.Equal(before, w.FindAllDescendants(c => c.ByName("Rename")).Length);   // still connected
    }

    [OptInFact]
    public void Trash_page_lists_an_accounts_trash_or_says_it_is_empty()
    {
        using var s = new CloudVaultSession();
        s.StartCore(); var w = s.StartTray(); s.WaitConnected(w);
        s.Go(w, "Trash"); Thread.Sleep(1000);
        s.FindText(w, "Show Trash").AsButton().Invoke();
        var msg = CloudVaultSession.Retry(() => { var t = s.Find(w, "Msg").Name; return t is "" or "Loading..." ? null : t; }, 40, "the trash result");
        Assert.True(msg.Contains("item(s)") || msg.Contains("empty"), msg);
    }
}
