using CloudVault.Core.Domain.SafeSave;
using Xunit;
namespace CloudVault.Domain.Tests;

public class SafeSaveTests
{
    private DateTimeOffset _now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private SafeSaveDetector D() => new(TimeSpan.FromSeconds(10), () => _now);
    private const long F = 1;

    [Fact] // Word/Excel: a.docx -> ~WRL1.tmp ; ~WRL3.tmp -> a.docx ; delete ~WRL1.tmp
    public void Word_pattern_transfers_drive_id_to_new_a_docx()
    {
        var d = D();
        Assert.True(d.Hold(10, "DRIVE1", F, "A.DOCX", out _));          // rename a.docx away
        _now = _now.AddSeconds(1);
        var t = d.OnNameTaken(11, F, "A.DOCX");                          // ~WRL3.tmp renamed onto a.docx
        Assert.Equal(new Transfer(10, "DRIVE1"), t);
        Assert.False(d.Hold(10, null, F, "~WRL0001.TMP", out _));        // old item is local-only now: deleting it holds nothing
        Assert.Empty(d.TakeExpired());
    }

    [Fact] // atomic replace
    public void Atomic_replace_direct()
    {
        Assert.Equal(new Transfer(5, "D"), SafeSaveDetector.DirectReplace(5, "D"));
        Assert.Null(SafeSaveDetector.DirectReplace(5, null));
    }

    [Fact] // backup rename: a.txt -> a.txt.bak ; create a.txt
    public void Backup_rename_then_create()
    {
        var d = D();
        d.Hold(1, "D1", F, "A.TXT", out _);
        Assert.Equal("D1", d.OnNameTaken(2, F, "A.TXT")!.DriveId);
    }

    [Fact] // delete then rename a.psd.tmp -> a.psd
    public void Delete_then_rename_onto_name()
    {
        var d = D();
        d.Hold(1, "D1", F, "A.PSD", out _);
        _now = _now.AddSeconds(9);
        Assert.NotNull(d.OnNameTaken(2, F, "A.PSD"));
    }

    [Fact]
    public void Window_expiry_releases_held_op()
    {
        var d = D();
        d.Hold(1, "D1", F, "A.TXT", out _);
        _now = _now.AddSeconds(10);
        Assert.Null(d.OnNameTaken(2, F, "A.TXT"));   // too late
        d.Hold(3, "D3", F, "B.TXT", out _);
        _now = _now.AddSeconds(11);
        Assert.Single(d.TakeExpired());
        Assert.Equal(0, d.HeldCount);
    }

    [Fact]
    public void Rename_away_then_delete_with_no_new_file_is_released_after_window()
    {
        var d = D();
        d.Hold(1, "D1", F, "A.TXT", out _);
        _now = _now.AddSeconds(10);
        Assert.Equal(1, d.TakeExpired().Single().ItemId);
    }

    [Fact]
    public void Two_overlapping_saves_same_name_release_the_first()
    {
        var d = D();
        d.Hold(1, "D1", F, "A.TXT", out _);
        d.Hold(2, "D2", F, "A.TXT", out var sup);
        Assert.Equal(1, sup!.ItemId);
        Assert.Equal("D2", d.OnNameTaken(3, F, "A.TXT")!.DriveId);
    }

    [Fact]
    public void Different_folder_does_not_match()
    {
        var d = D();
        d.Hold(1, "D1", 1, "A.TXT", out _);
        Assert.Null(d.OnNameTaken(2, 2, "A.TXT"));
    }

    [Fact]
    public void Local_only_item_surviving_60s_after_last_close_is_due()
    {
        var tr = new LocalOnlyTracker(TimeSpan.FromSeconds(60), () => _now);
        tr.Track(7, handleOpen: true);
        _now = _now.AddSeconds(100);
        Assert.Empty(tr.TakeDue());              // still open
        tr.HandleClosedLast(7);
        _now = _now.AddSeconds(59);
        Assert.Empty(tr.TakeDue());
        _now = _now.AddSeconds(1);
        Assert.Equal([7L], tr.TakeDue());
    }

    [Fact]
    public void Local_only_item_deleted_before_60s_is_never_due()
    {
        var tr = new LocalOnlyTracker(TimeSpan.FromSeconds(60), () => _now);
        tr.Track(7, handleOpen: false);
        tr.Forget(7);
        _now = _now.AddMinutes(5);
        Assert.Empty(tr.TakeDue());
    }
}
