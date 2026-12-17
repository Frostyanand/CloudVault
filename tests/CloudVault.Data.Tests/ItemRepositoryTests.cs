using CloudVault.Core.Data;
using Microsoft.Data.Sqlite;
using Xunit;
namespace CloudVault.Data.Tests;

public sealed class ItemRepositoryTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"cv-{Guid.NewGuid():N}.db");
    private readonly SqliteConnection _c;
    private readonly ItemRepository _r;
    private readonly long _root;
    public ItemRepositoryTests()
    {
        _c = Database.Open(_path); Database.Migrate(_c);
        using (var cmd = _c.CreateCommand()) { cmd.CommandText = "INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES('a','e@x','alex','u','ACTIVE',0,0)"; cmd.ExecuteNonQuery(); }
        _r = new ItemRepository(_c, "a");
        _root = _r.InsertRoot("ROOT", "alex");
    }
    public void Dispose() { _c.Dispose(); SqliteConnection.ClearAllPools(); foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(f); }

    private static ItemRow F(string id, string name, long? created = null, bool folder = false, string? mime = "text/plain") =>
        ItemRow.New("a", id, null, name, folder, folder ? "application/vnd.google-apps.folder" : mime, created: created is null ? null : DateTimeOffset.FromFileTime(created.Value));

    [Fact] public void A_5000_item_folder_lists_in_pages_well_under_300_ms()
    {
        // spec 'Targets': 5,000-item listing under 300 ms (index only; Explorer asks for 512 entries at a time)
        using (var tx = _c.BeginTransaction())
        {
            for (var i = 0; i < 5000; i++) _r.Insert(F($"id{i}", $"file {i:D5}.txt") with { ParentItemId = _root, Size = i });
            tx.Commit();
        }
        _r.Children(_root, null, 512);   // warm the statement cache like a running Core would
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var seen = 0; string? after = null;
        while (true)
        {
            var page = _r.Children(_root, after, 512);
            if (page.Count == 0) break;
            seen += page.Count; after = CloudVault.Core.Domain.Naming.NameMapper.Key(page[^1].WinName);
        }
        sw.Stop();
        Assert.Equal(5000, seen);
        Assert.True(sw.ElapsedMilliseconds < 300, $"listing took {sw.ElapsedMilliseconds} ms");
    }

    [Fact] public void Special_characters_are_mapped_and_looked_up_case_insensitively()
    {
        var id = _r.Insert(F("1", "a:b?.txt") with { ParentItemId = _root });
        Assert.Equal("a\uFF1Ab\uFF1F.txt", _r.GetById(id)!.WinName);
        Assert.NotNull(_r.Lookup(_root, "A\uFF1Ab\uFF1F.TXT"));
    }

    [Fact] public void Finishing_an_upload_whose_file_the_poller_already_inserted_merges_the_two_rows()
    {
        // crash during upload: Drive got the file, the change feed created its own row, then the retried op adopts it
        var local = _r.InsertLocal("a", _root, "f1.bin", false, "application/octet-stream");
        var echo = _r.Insert(F("DRIVE-1", "f1.bin") with { ParentItemId = _root, Size = 9, Md5 = "abc" });
        _r.SetDriveIdentity(local, "DRIVE-1", "abc", "rev1", 1, 9);
        Assert.Null(_r.GetById(echo));
        Assert.Equal("DRIVE-1", _r.GetById(local)!.DriveId);
        Assert.Equal(local, _r.GetByDriveId("DRIVE-1")!.ItemId);
        Assert.Single(_r.Children(_root, null, 10));
        Assert.Equal("f1.bin", _r.GetById(local)!.WinName);
    }

    [Fact] public void Finishing_an_operation_for_a_row_that_was_replaced_leaves_the_row_that_took_over_its_identity_alone()
    {
        // found by scripts/soak.py: a rename was in flight while a safe-save moved the file's Drive identity to a new row
        var old = _r.Insert(F("DRIVE-1", "a.bin") with { ParentItemId = _root, Size = 9 });
        var heir = _r.InsertLocal("a", _root, "b.bin", false, "application/octet-stream");
        _r.TransferIdentity(old, heir); _r.DeleteRow(old);
        _r.SetDriveIdentity(old, "DRIVE-1", "abc", "rev1", 2, 9);                     // the old operation reports back
        Assert.NotNull(_r.GetById(heir)); Assert.Equal("DRIVE-1", _r.GetById(heir)!.DriveId);
    }

    [Fact] public void An_echoed_folder_donates_its_children_to_the_local_folder_it_merges_into()
    {
        var local = _r.InsertLocal("a", _root, "dir", true, "application/vnd.google-apps.folder");
        var echo = _r.Insert(F("DIR-1", "dir", folder: true) with { ParentItemId = _root });
        var kid = _r.Insert(F("KID-1", "k.txt") with { ParentItemId = echo });
        _r.SetDriveIdentity(local, "DIR-1", null, null, null, 0);
        Assert.Null(_r.GetById(echo));
        Assert.Equal(local, _r.GetById(kid)!.ParentItemId);
    }

    [Fact] public void Duplicates_get_suffixes_and_are_stable_after_the_original_is_trashed()
    {
        var a = _r.Insert(F("1", "p.jpg", 100) with { ParentItemId = _root });
        var b = _r.Insert(F("2", "p.jpg", 200) with { ParentItemId = _root });
        Assert.Equal("p.jpg", _r.GetById(a)!.WinName);
        Assert.Equal("p (2).jpg", _r.GetById(b)!.WinName);
        _r.SetTrashed(a);
        Assert.Equal("p (2).jpg", _r.GetById(b)!.WinName);
        var c = _r.Insert(F("3", "p.jpg", 300) with { ParentItemId = _root });
        Assert.Equal("p.jpg", _r.GetById(c)!.WinName);       // the plain name is free again
    }

    [Fact] public void Bulk_tree_insert_places_children_under_their_parents_with_one_name_pass_per_folder()
    {
        var rows = new List<(ItemRow, string)>
        {
            (F("d1", "dir", 1, true), "ROOT"), (F("f1", "x.txt", 2), "ROOT"), (F("f2", "x.txt", 3), "ROOT"), (F("g1", "g.txt", 4), "d1"),
        };
        Assert.Equal(4, _r.InsertTree(rows, "ROOT", _root));
        var d1 = _r.GetByDriveId("d1")!;
        Assert.Equal("g.txt", _r.Children(d1.ItemId, null, 10).Single().WinName);
        Assert.Equal(new[] { "dir", "x (2).txt", "x.txt" }, _r.Children(_root, null, 10).Select(x => x.WinName).Order(StringComparer.Ordinal));
    }

    [Fact] public void Children_are_paged_filtered_and_exclude_trashed()
    {
        for (var i = 0; i < 25; i++) _r.Insert(F($"f{i}", $"file{i:00}.txt") with { ParentItemId = _root });
        _r.SetTrashed(_r.GetByDriveId("f3")!.ItemId);
        var p1 = _r.Children(_root, null, 10);
        var p2 = _r.Children(_root, p1[^1].WinName.ToUpperInvariant(), 100);
        Assert.Equal(10, p1.Count); Assert.Equal(14, p2.Count);
        Assert.DoesNotContain(p1.Concat(p2), x => x.DriveId == "f3");
        Assert.Single(_r.Children(_root, null, 100, "FILE07%"));
    }

    [Fact] public void Trashing_a_folder_hides_its_descendants()
    {
        var d = _r.Insert(F("d", "d", folder: true) with { ParentItemId = _root });
        var f = _r.Insert(F("f", "f") with { ParentItemId = d });
        _r.SetTrashed(d);
        Assert.True(_r.GetById(f)!.Trashed);
    }

    [Fact] public void Rename_updates_the_windows_name_and_avoids_collisions()
    {
        var a = _r.Insert(F("1", "a.txt", 1) with { ParentItemId = _root });
        var b = _r.Insert(F("2", "b.txt", 2) with { ParentItemId = _root });
        _r.Update(b, _r.GetById(b)! with { DriveName = "a.txt" });
        Assert.Equal("a (2).txt", _r.GetById(b)!.WinName);
        Assert.Equal("a.txt", _r.GetById(a)!.WinName);
    }

    [Fact] public void Ten_thousand_item_folder_lists_quickly()
    {
        using var tx = _c.BeginTransaction();
        var rows = Enumerable.Range(0, 10_000).Select(i => (F($"f{i}", $"file{i}.bin", i), "ROOT")).ToList();
        _r.InsertTree(rows, "ROOT", _root);
        tx.Commit();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var page = _r.Children(_root, null, 5000);
        sw.Stop();
        Assert.Equal(5000, page.Count);
        Assert.True(sw.ElapsedMilliseconds < 300, $"{sw.ElapsedMilliseconds} ms");
    }
}
