using System.Text;
using CloudVault.Core.Data;
using CloudVault.Core.Domain.Queue;
using CloudVault.Core.FileSystem;
using Microsoft.Data.Sqlite;
using Xunit;
namespace CloudVault.FileSystem.Tests;

sealed class FakeData : IFileDataProvider
{
    public Dictionary<long, byte[]> Content = new();
    public int Read(ItemRow item, long offset, Span<byte> buffer)
    {
        var d = Content.GetValueOrDefault(item.ItemId) ?? new byte[item.Size];
        var n = (int)Math.Max(0, Math.Min(buffer.Length, d.Length - offset));
        d.AsSpan((int)offset, n).CopyTo(buffer); return n;
    }
}

public sealed class WriteServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cvw-" + Guid.NewGuid().ToString("N"));
    private readonly SqliteConnection _c;
    private readonly ItemRepository _items;
    private readonly OperationRepository _ops;
    private readonly FakeData _data = new();
    private readonly WriteService _w;
    private DateTimeOffset _now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private readonly long _root;

    public WriteServiceTests()
    {
        Directory.CreateDirectory(_dir);
        _c = Database.Open(Path.Combine(_dir, "t.db")); Database.Migrate(_c);
        foreach (var a in new[] { "a", "b" })
            new SqliteCommand($"INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES('{a}','{a}@x','{a}','u{a}','ACTIVE',0,0)", _c).ExecuteNonQuery();
        _items = new ItemRepository(_c, "a"); _ops = new OperationRepository(_c);
        _root = _items.InsertRoot("ROOT", "a");
        _w = new WriteService(_c, "a", WriteOptions.Defaults(Path.Combine(_dir, "staging")), _data, () => _now);
    }
    public void Dispose() { _w.Dispose(); _c.Dispose(); SqliteConnection.ClearAllPools(); try { Directory.Delete(_dir, true); } catch { } }

    private ItemRow Root => _items.GetById(_root)!;
    private ItemRow Synced(string name, string drive, string rev = "r1", string content = "original")
    {
        var id = _items.Insert(ItemRow.New("a", drive, _root, name, false, "text/plain", size: content.Length, md5: "m", rev: rev, version: 3) with { ParentItemId = _root });
        _data.Content[id] = Encoding.UTF8.GetBytes(content);
        return _items.GetById(id)!;
    }
    private ItemRow Find(string name) => _items.Lookup(_root, name) ?? throw new Exception("missing " + name);
    private ItemRow Create(string name, string content)
    {
        var r = _w.CreateItem(Root, name, false);
        _w.Opened(r.ItemId); _w.Write(r, 0, Encoding.UTF8.GetBytes(content), false); _w.Closed(r.ItemId);
        return Find(name);
    }
    private void Advance(int s) { _now = _now.AddSeconds(s); _w.Tick(); }
    private List<OperationRow> Live() => _ops.Live("a");
    private static string Name(OperationRow o) => o.Kind.ToString();

    [Fact] public void New_file_uploads_only_after_close_plus_debounce()
    {
        Create("hello.txt", "hi");
        Advance(3); Assert.Empty(Live());
        Advance(3);
        var op = Assert.Single(Live());
        Assert.Equal(OpKind.UploadNew, op.Kind);
    }

    [Fact] public void Open_handle_blocks_upload_even_after_debounce()
    {
        var r = _w.CreateItem(Root, "log.txt", false); _w.Opened(r.ItemId); _w.Write(r, 0, [1], false);
        Advance(30); Assert.Empty(Live());
        _w.Closed(r.ItemId); Advance(6); Assert.Single(Live());
    }

    [Fact] public void Word_save_cycle_becomes_one_upload_update_of_the_original()
    {
        var doc = Synced("a.docx", "D1", "r1");
        var tmp3 = Create("~WRL0003.tmp", "new content");
        _w.Rename(Find("a.docx"), Root, "~WRL0001.tmp", false);
        _w.Rename(tmp3, Root, "a.docx", true);
        _w.Delete(Find("~WRL0001.tmp"));
        Advance(6); Advance(6);

        var a = Find("a.docx");
        Assert.Equal("D1", a.DriveId); Assert.Equal("LOCAL_MODIFIED", a.LocalState);
        var op = Assert.Single(Live());
        Assert.Equal(OpKind.UploadUpdate, op.Kind); Assert.Equal(a.ItemId, op.ItemId); Assert.Contains("r1", op.Payload);
        Assert.Null(_items.Lookup(_root, "~WRL0001.tmp")); Assert.Null(_items.Lookup(_root, "~WRL0003.tmp"));
    }

    [Fact] public void Atomic_replace_via_rename_onto_existing_name()
    {
        Synced("a.txt", "D1", "r1");
        var tmp = Create("a.txt.tmp", "v2");
        _w.Rename(tmp, Root, "a.txt", replaceIfExists: true);
        Advance(6);
        Assert.Equal("D1", Find("a.txt").DriveId);
        Assert.Equal([OpKind.UploadUpdate], Live().Select(o => o.Kind).ToArray());
    }

    [Fact] public void Atomic_replace_over_a_file_that_was_just_renamed_still_renames_it_on_Drive()
    {
        // found by scripts/soak.py: rename a.txt -> b.txt (op held), then save b.txt via temp file + replace. Drive must end up named b.txt with the new content.
        Synced("a.txt", "D1", "r1");
        _w.Rename(Find("a.txt"), Root, "b.txt", false);
        var tmp = Create("b.txt.tmp", "v2");
        _w.Rename(tmp, Root, "b.txt", replaceIfExists: true);
        Advance(6);
        var b = Find("b.txt");
        Assert.Equal("D1", b.DriveId);
        var kinds = Live().Select(o => o.Kind).OrderBy(k => k).ToArray();
        Assert.Contains(OpKind.UploadUpdate, kinds);
        Assert.Contains(Live(), o => o.Kind is OpKind.Rename or OpKind.Move && o.ItemId == b.ItemId);
    }

    [Fact] public void Atomic_replace_over_a_file_that_was_just_moved_still_moves_it_on_Drive()
    {
        Synced("a.txt", "D1", "r1");
        var dir = _w.CreateItem(Root, "sub", true);
        _w.Rename(Find("a.txt"), Find("sub"), "a.txt", false);                    // pending Move into sub
        var sub = Find("sub");
        var tmp = _w.CreateItem(sub, "a.txt.tmp", false); _w.Opened(tmp.ItemId); _w.Write(tmp, 0, Encoding.UTF8.GetBytes("v2"), false); _w.Closed(tmp.ItemId);
        _w.Rename(_items.Lookup(sub.ItemId, "a.txt.tmp")!, sub, "a.txt", replaceIfExists: true);
        Advance(6);
        var moved = _items.Lookup(sub.ItemId, "a.txt")!;
        Assert.Equal("D1", moved.DriveId);
        Assert.Contains(Live(), o => o.Kind == OpKind.Move && o.ItemId == moved.ItemId);
    }

    [Fact] public void Deleting_a_folder_waits_for_pending_moves_of_files_out_of_it()
    {
        // found by scripts/soak.py: the folder was trashed on Drive before the file's move out of it ran, so Drive trashed the file with it
        var from = _w.CreateItem(Root, "from", true); var to = _w.CreateItem(Root, "to", true);
        var f = Synced("a.txt", "D1", "r1");
        _items.Relocate(f.ItemId, from.ItemId, "a.txt");
        _items.SetDriveIdentity(from.ItemId, "DF", null, null, null, 0); _items.SetDriveIdentity(to.ItemId, "DT", null, null, null, 0);
        foreach (var o in Live().Where(o => o.Kind == OpKind.CreateFolder)) _ops.SetState(o.OpId, OpState.Done);       // both folders already exist on Drive
        _w.Rename(_items.GetById(f.ItemId)!, Find("to"), "a.txt", false);                          // Move from -> to, still pending
        var move = Live().Single(o => o.Kind == OpKind.Move);
        _w.Delete(Find("from"));
        var trash = Live().Single(o => o.Kind == OpKind.Trash && o.ItemId == from.ItemId);
        Assert.Contains(move.OpId.ToString(), trash.Payload);                                      // "waitFor": [moveOpId]
        Assert.Contains("waitFor", trash.Payload);
    }

    [Fact] public void Backup_rename_then_create_same_name()
    {
        Synced("a.txt", "D1", "r1");
        _w.Rename(Find("a.txt"), Root, "a.txt.bak", false);
        var fresh = Create("a.txt", "v2");
        _w.Delete(Find("a.txt.bak"));
        Advance(6); Advance(6);
        Assert.Equal("D1", Find("a.txt").DriveId);
        Assert.Equal([OpKind.UploadUpdate], Live().Select(o => o.Kind).ToArray());
    }

    [Fact] public void Delete_then_rename_temp_onto_name()
    {
        Synced("a.psd", "D1", "r1");
        _w.Delete(Find("a.psd"));
        var tmp = Create("a.psd.bak", "layers");          // not a temp pattern: a real new file renamed onto the name
        _w.Rename(tmp, Root, "a.psd", false);
        Advance(6);
        Assert.Equal("D1", Find("a.psd").DriveId);
        Assert.DoesNotContain(Live(), o => o.Kind == OpKind.Trash);
    }

    [Fact] public void Delete_of_synced_file_trashes_only_after_the_hold_window()
    {
        var f = Synced("x.txt", "D1");
        _w.Delete(f);
        Assert.Null(_items.Lookup(_root, "x.txt"));                                  // hidden at once
        Assert.Null(_ops.Claim("a", _now.AddSeconds(5), false, true));               // still held
        var op = _ops.Claim("a", _now.AddSeconds(11), false, true)!;
        Assert.Equal(OpKind.Trash, op.Kind); Assert.Contains("D1", op.Payload);
    }

    [Fact] public void Deleting_a_never_uploaded_file_leaves_no_trace()
    {
        var f = Create("tmp.txt", "x");
        _w.Delete(f);
        Advance(30);
        Assert.Empty(Live()); Assert.Null(_items.Lookup(_root, "tmp.txt"));
    }

    [Fact] public void Browser_download_rename_uploads_once_under_final_name()
    {
        var d = _w.CreateItem(Root, "x.zip.crdownload", false);
        _w.Opened(d.ItemId); _w.Write(d, 0, new byte[100], false); _w.Closed(d.ItemId);
        Advance(10); Assert.Empty(Live());
        _w.Rename(Find("x.zip.crdownload"), Root, "x.zip", false);
        Advance(6);
        var op = Assert.Single(Live()); Assert.Equal(OpKind.UploadNew, op.Kind); Assert.Equal(Find("x.zip").ItemId, op.ItemId);
    }

    [Fact] public void Temp_file_that_survives_60_seconds_is_uploaded()
    {
        Create("~scratch.tmp", "keep me");
        Advance(30); Assert.Empty(Live());
        Advance(40); Advance(6);
        Assert.Single(Live());
    }

    [Fact] public void Never_created_names_are_refused()
    {
        var ex = Assert.Throws<WriteException>(() => _w.CreateItem(Root, "Thumbs.db", false));
        Assert.Equal(Fsp.FileSystemBase.STATUS_ACCESS_DENIED, ex.NtStatus);
    }

    [Fact] public void Rename_across_accounts_returns_not_same_device()
    {
        var f = Synced("x.txt", "D1");
        var other = new ItemRow(99, "b", "RB", null, "b", "b", true, "FOLDER", null, 0, null, null, null, null, null, null, null, false, "SYNCED");
        Assert.Equal(Fsp.FileSystemBase.STATUS_NOT_SAME_DEVICE, Assert.Throws<WriteException>(() => _w.Rename(f, other, "x.txt", false)).NtStatus);
    }

    [Fact] public void Plain_rename_of_synced_file_is_a_delayed_rename_op()
    {
        var f = Synced("old.txt", "D1");
        _w.Rename(f, Root, "new.txt", false);
        Assert.Equal("new.txt", Find("new.txt").DriveName);
        Assert.Null(_ops.Claim("a", _now.AddSeconds(1), false, true));
        Assert.Equal(OpKind.Rename, _ops.Claim("a", _now.AddSeconds(11), false, true)!.Kind);
    }

    [Fact] public void Editing_a_synced_file_downloads_into_staging_then_uploads_an_update_with_base_revision()
    {
        var f = Synced("doc.txt", "D1", "r7", "abcdef");
        _w.Opened(f.ItemId); _w.Write(f, 3, Encoding.UTF8.GetBytes("XY"), false); _w.Closed(f.ItemId);
        var buf = new byte[6]; _w.ReadStaging(f.ItemId, 0, buf);
        Assert.Equal("abcXYf", Encoding.UTF8.GetString(buf));
        Advance(6);
        var op = Assert.Single(Live()); Assert.Equal(OpKind.UploadUpdate, op.Kind); Assert.Contains("r7", op.Payload);
    }

    [Fact] public void Overwrite_does_not_download_the_old_content()
    {
        var f = Synced("big.bin", "D1", "r1", "old old old");
        _data.Content.Remove(f.ItemId);
        _w.Opened(f.ItemId); _w.Truncate(f); _w.Write(f, 0, [1, 2, 3], false); _w.Closed(f.ItemId);
        Assert.Equal(3, _w.StagedSize(f.ItemId));
    }

    [Fact] public void Folder_creation_is_queued_and_child_upload_depends_on_it()
    {
        var d = _w.CreateItem(Root, "Photos", true);
        var child = _w.CreateItem(_items.GetById(d.ItemId)!, "a.jpg", false);
        _w.Opened(child.ItemId); _w.Write(child, 0, [1], false); _w.Closed(child.ItemId);
        Advance(6);
        var ops = Live();
        var mk = ops.Single(o => o.Kind == OpKind.CreateFolder); var up = ops.Single(o => o.Kind == OpKind.UploadNew);
        Assert.Equal(mk.OpId, up.DependsOn);
    }

    [Fact] public void Setting_modified_time_queues_a_debounced_metadata_patch_once()
    {
        var f = Synced("t.txt", "D1");
        _w.SetModifiedTime(f, DateTimeOffset.UtcNow.ToFileTime()); _w.SetModifiedTime(f, DateTimeOffset.UtcNow.AddMinutes(1).ToFileTime());
        Assert.Single(Live());
        Assert.Null(_ops.Claim("a", _now.AddSeconds(2), false, true));
        Assert.NotNull(_ops.Claim("a", _now.AddSeconds(6), false, true));
    }
}

public sealed class UploadDedupTests
{
    [Fact] public void Tick_does_not_queue_a_second_upload_while_the_first_is_running()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cvw-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        using var c = Database.Open(Path.Combine(dir, "t.db")); Database.Migrate(c);
        new SqliteCommand("INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES('a','a@x','a','u','ACTIVE',0,0)", c).ExecuteNonQuery();
        var items = new ItemRepository(c, "a"); var ops = new OperationRepository(c); var root = items.InsertRoot("ROOT", "a");
        var now = DateTimeOffset.UtcNow;
        using var w = new WriteService(c, "a", WriteOptions.Defaults(Path.Combine(dir, "stg")), new FakeData(), () => now);
        var f = w.CreateItem(items.GetById(root)!, "x.bin", false);
        w.Opened(f.ItemId); w.Write(f, 0, [1, 2, 3], false); w.Closed(f.ItemId);
        now = now.AddSeconds(6); w.Tick();
        Assert.NotNull(ops.Claim("a", now, false, false));                 // upload is now RUNNING
        now = now.AddSeconds(2); w.Tick(); w.Tick();
        Assert.Single(ops.ByState("RUNNING"));
        Assert.DoesNotContain(ops.Live("a"), o => o.State == OpState.Pending);
        c.Dispose(); SqliteConnection.ClearAllPools(); try { Directory.Delete(dir, true); } catch { }
    }
}

public sealed class MoveGuardTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cvg-" + Guid.NewGuid().ToString("N"));
    private readonly SqliteConnection _c; private readonly ItemRepository _a, _b; private readonly OperationRepository _ops; private readonly FakeData _data = new();
    private readonly WriteService _w; private DateTimeOffset _now = DateTimeOffset.UtcNow; private readonly long _rootA, _rootB;
    private bool _fullyRead = true;

    public MoveGuardTests()
    {
        Directory.CreateDirectory(_dir);
        _c = Database.Open(Path.Combine(_dir, "t.db")); Database.Migrate(_c);
        foreach (var x in new[] { "a", "b" })
            new SqliteCommand($"INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES('{x}','{x}@x','{x}','u{x}','ACTIVE',0,0)", _c).ExecuteNonQuery();
        _a = new ItemRepository(_c, "a"); _b = new ItemRepository(_c, "b"); _ops = new OperationRepository(_c);
        _rootA = _a.InsertRoot("RA", "a"); _rootB = _b.InsertRoot("RB", "b");
        _w = new WriteService(_c, "", WriteOptions.Defaults(Path.Combine(_dir, "staging")), _data, () => _now) { WasFullyReadRecently = _ => _fullyRead };
    }
    public void Dispose() { _w.Dispose(); _c.Dispose(); SqliteConnection.ClearAllPools(); try { Directory.Delete(_dir, true); } catch { } }

    private ItemRow SourceInA(string name, string content)
    {
        var id = _a.Insert(ItemRow.New("a", "da-" + name, _rootA, name, false, "text/plain", size: content.Length, md5: "m", rev: "r1", version: 1) with { ParentItemId = _rootA });
        _data.Content[id] = System.Text.Encoding.UTF8.GetBytes(content); return _a.GetById(id)!;
    }
    private ItemRow CopyInB(string name, string content)
    {
        var r = _w.CreateItem(_b.GetById(_rootB)!, name, false);
        _w.Opened(r.ItemId); _w.Write(r, 0, System.Text.Encoding.UTF8.GetBytes(content), false); _w.Closed(r.ItemId);
        return _b.Lookup(_rootB, name)!;
    }
    private void Advance(int s) { _now = _now.AddSeconds(s); _w.Tick(); }
    private OperationRow? TrashOfA() => _ops.Live("a").FirstOrDefault(o => o.Kind == OpKind.Trash);

    [Fact] public void Deleting_a_just_copied_file_waits_for_the_other_accounts_upload()
    {
        var src = SourceInA("report.pdf", "payload");
        var copy = CopyInB("report.pdf", "payload");               // Explorer wrote the copy into B…
        _w.Delete(src);                                             // …then deleted the original in A
        var trash = TrashOfA()!;
        Assert.Contains("moveGuard", trash.Payload);
        Assert.Null(trash.DependsOn);                               // B's upload does not exist yet (debounce)
        Advance(6);                                                 // now it does and the trash is linked to it
        var upload = _ops.Live("b").Single(o => o.Kind == OpKind.UploadNew);
        Assert.Equal(upload.OpId, TrashOfA()!.DependsOn);
        Assert.True((TrashOfA()!.NextAttempt ?? DateTimeOffset.MinValue) > _now.AddSeconds(30));   // and holds for the guard window
    }

    [Fact] public void A_delete_with_no_matching_copy_is_an_ordinary_trash()
    {
        var src = SourceInA("lonely.txt", "x");
        _w.Delete(src);
        Assert.DoesNotContain("moveGuard", TrashOfA()!.Payload);
    }

    [Fact] public void A_file_that_was_not_just_read_is_not_guarded()
    {
        _fullyRead = false;
        var src = SourceInA("old.txt", "same"); CopyInB("old.txt", "same");
        _w.Delete(src);
        Assert.DoesNotContain("moveGuard", TrashOfA()!.Payload);
    }

    [Fact] public void A_different_size_is_not_a_move()
    {
        var src = SourceInA("doc.txt", "12345"); CopyInB("doc.txt", "123");
        _w.Delete(src);
        Assert.DoesNotContain("moveGuard", TrashOfA()!.Payload);
    }

    [Fact] public void When_the_copys_upload_already_exists_the_trash_depends_on_it_immediately()
    {
        var copy = CopyInB("late.bin", "abc"); Advance(6);          // B's upload is queued first
        var src = SourceInA("late.bin", "abc");
        _w.Delete(src);
        Assert.Equal(_ops.Live("b").Single(o => o.Kind == OpKind.UploadNew).OpId, TrashOfA()!.DependsOn);
    }
}
