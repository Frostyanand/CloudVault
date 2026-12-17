using System.Text.Json.Nodes;
using CloudVault.Core.Data;
using CloudVault.Core.Domain.Google;
using CloudVault.Core.Domain.Queue;
using CloudVault.Core.Google;
using CloudVault.Core.Queue;
using Microsoft.Data.Sqlite;
using Xunit;
namespace CloudVault.Queue.Tests;

public sealed class ExecutorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cvq-" + Guid.NewGuid().ToString("N"));
    private readonly SqliteConnection _c;
    private readonly ItemRepository _items;
    private readonly OperationRepository _ops;
    private readonly FakeGateway _gw = new();
    private readonly long _root;
    private DateTimeOffset _now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private readonly List<string> _log = [];

    public ExecutorTests()
    {
        Directory.CreateDirectory(_dir);
        _c = Database.Open(Path.Combine(_dir, "t.db")); Database.Migrate(_c);
        new SqliteCommand("INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES('a','a@x','a','u','ACTIVE',0,0)", _c).ExecuteNonQuery();
        _items = new ItemRepository(_c, "a"); _ops = new OperationRepository(_c); _root = _items.InsertRoot("ROOT", "a");
        _gw.Seed("ROOT", "My Drive", "x", folder: true);
    }
    public void Dispose() { _c.Dispose(); SqliteConnection.ClearAllPools(); try { Directory.Delete(_dir, true); } catch { } }

    private OperationExecutor Exec(long chunk = 256 * 1024) => new(_c, "a", _gw, new ExecutorOptions(ChunkBytes: chunk), () => _now) { Log = _log.Add };

    private (long ItemId, string Path) NewLocalFile(string name, byte[] data, long? parent = null)
    {
        var id = _items.InsertLocal("a", parent ?? _root, name, false, "text/plain");
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(path, data);
        new SqliteCommand($"INSERT INTO local_files(item_id,path,dirty,last_write) VALUES({id},'{path.Replace("'", "''")}',1,100)", _c).ExecuteNonQuery();
        return (id, path);
    }

    private OperationRow Enq(OpKind k, long item, JsonObject? p = null, long? dep = null) => _ops.Get(_ops.Enqueue("a", k, item, p ?? new JsonObject { ["itemId"] = item }, dep))!;
    private async Task<OperationRow> Run(OperationRow op, long chunk = 256 * 1024)
    {
        var claimed = _ops.Claim("a", _now, false, op.Kind is not (OpKind.UploadNew or OpKind.UploadUpdate))!;
        await Exec(chunk).RunAsync(claimed, default);
        return _ops.Get(op.OpId)!;
    }
    private static byte[] Bytes(int n) { var b = new byte[n]; new Random(3).NextBytes(b); return b; }

    [Fact] public async Task Upload_new_file_matches_md5_records_identity_clears_dirty_and_writes_ledger()
    {
        var data = Bytes(600_000); var (id, _) = NewLocalFile("a.bin", data);
        var op = Enq(OpKind.UploadNew, id);
        Assert.Equal(OpState.Done, (await Run(op)).State);
        var row = _items.GetById(id)!;
        Assert.NotNull(row.DriveId); Assert.Equal(FakeGateway.Md5(data), row.Md5); Assert.Equal("SYNCED", row.LocalState);
        Assert.Equal(data, _gw.Content[row.DriveId!]);
        Assert.Equal(0L, new SqliteCommand($"SELECT dirty FROM local_files WHERE item_id={id}", _c).ExecuteScalar());
        Assert.Equal(600_000L, new SqliteCommand("SELECT SUM(bytes) FROM upload_ledger", _c).ExecuteScalar());
        Assert.Equal(_gw.Files["ROOT"].Id, _gw.Files[row.DriveId!].Parents[0]);
    }

    [Fact] public async Task Interrupted_upload_resumes_from_stored_offset_with_one_session_and_matching_md5()
    {
        var data = Bytes(1_048_576); var (id, _) = NewLocalFile("big.bin", data);
        var op = Enq(OpKind.UploadNew, id);
        var chunks = 0;
        _gw.Fail = call => call == "chunk" && ++chunks == 3 ? new DriveException(RetryAction.Backoff, 503, null, "net") : null;
        var after = await Run(op);
        Assert.Equal(OpState.WaitRetry, after.State);
        Assert.True(after.UploadOffset > 0); Assert.NotNull(after.UploadSessionUri);

        _gw.Fail = null; _now = _now.AddMinutes(5);
        Assert.Equal(OpState.Done, (await Run(op)).State);
        Assert.Equal(1, _gw.Starts);
        Assert.Contains(_log, l => l.Contains("resumed upload at offset"));
        Assert.Equal(FakeGateway.Md5(data), _items.GetById(id)!.Md5);
    }

    [Fact] public async Task Expired_session_restarts_from_zero()
    {
        var data = Bytes(300_000); var (id, _) = NewLocalFile("a.bin", data);
        var op = Enq(OpKind.UploadNew, id);
        _ops.SetUploadSession(op.OpId, "https://upload/gone", 262144, 300_000);
        Assert.Equal(OpState.Done, (await Run(op)).State);
        Assert.Equal(1, _gw.Starts);
    }

    [Fact] public async Task Retry_after_a_lost_response_adopts_the_existing_file_instead_of_creating_twice()
    {
        var data = Bytes(1000); var (id, _) = NewLocalFile("a.bin", data);
        var op = Enq(OpKind.UploadNew, id);
        _gw.Files["Z1"] = new DriveFile("Z1", "a.bin", "text/plain", ["ROOT"], 1000, FakeGateway.Md5(data), "r9", 1, null, null, false, null, null, true, true, op.IdempotencyKey);
        new SqliteCommand($"UPDATE operations SET attempts=1 WHERE op_id={op.OpId}", _c).ExecuteNonQuery();
        Assert.Equal(OpState.Done, (await Run(op)).State);
        Assert.Equal("Z1", _items.GetById(id)!.DriveId); Assert.Equal(0, _gw.Starts);
    }

    [Fact] public async Task Update_with_changed_remote_revision_creates_a_conflict_copy_and_keeps_both()
    {
        var f = _gw.Seed("D1", "doc.txt", "ROOT", Bytes(10), "r2");
        var itemId = _items.Insert(ItemRow.New("a", "D1", _root, "doc.txt", false, "text/plain", size: 10, rev: "r1", version: 1) with { ParentItemId = _root });
        var path = Path.Combine(_dir, "stg"); File.WriteAllBytes(path, Bytes(77));
        new SqliteCommand($"INSERT INTO local_files(item_id,path,base_revision_id,dirty,last_write) VALUES({itemId},'{path}','r1',1,100)", _c).ExecuteNonQuery();
        var op = Enq(OpKind.UploadUpdate, itemId, new JsonObject { ["itemId"] = itemId });
        Assert.Equal(OpState.Done, (await Run(op)).State);

        Assert.Equal("r2", _items.GetById(itemId)!.HeadRevisionId);                       // original takes the remote version
        var conflict = new SqliteCommand("SELECT conflict_item_id FROM conflicts WHERE reason='REMOTE_CHANGED'", _c).ExecuteScalar();
        Assert.NotNull(conflict);
        var copy = _items.GetById((long)conflict!)!;
        Assert.Contains("(conflict ", copy.WinName); Assert.EndsWith(".txt", copy.WinName);
        Assert.Contains(_ops.Live("a"), o => o.Kind == OpKind.UploadNew && o.ItemId == copy.ItemId);   // local content will upload under the new name
    }

    [Fact] public async Task Update_without_conflict_uploads_over_the_same_file_id()
    {
        var old = Bytes(10); _gw.Seed("D1", "doc.txt", "ROOT", old, "r1");
        var itemId = _items.Insert(ItemRow.New("a", "D1", _root, "doc.txt", false, "text/plain", size: 10, rev: "r1", version: 1) with { ParentItemId = _root });
        var nu = Bytes(500); var path = Path.Combine(_dir, "stg"); File.WriteAllBytes(path, nu);
        new SqliteCommand($"INSERT INTO local_files(item_id,path,base_revision_id,dirty,last_write) VALUES({itemId},'{path}','r1',1,100)", _c).ExecuteNonQuery();
        var op = Enq(OpKind.UploadUpdate, itemId, new JsonObject { ["itemId"] = itemId });
        Assert.Equal(OpState.Done, (await Run(op)).State);
        Assert.Equal("D1", _items.GetById(itemId)!.DriveId); Assert.Equal(nu, _gw.Content["D1"]);
        Assert.NotEqual("r1", _items.GetById(itemId)!.HeadRevisionId);
    }

    [Fact] public async Task A_file_overwritten_while_it_uploads_keeps_its_new_size_and_is_uploaded_again()
    {
        // found by scripts/test_overwrite_race.py: the finished upload used to write the OLD size back, so reads of the new content were cut short
        var (id, path) = NewLocalFile("grow.bin", Bytes(1000));
        var op = Enq(OpKind.UploadNew, id);
        _gw.Fail = call =>
        {
            if (call != "chunk") return null;
            File.WriteAllBytes(path, Bytes(50_000));                                                 // the user overwrites it mid-upload
            _items.SetSizeAndTime(id, 50_000, 12345);
            new SqliteCommand($"UPDATE local_files SET last_write=last_write+10 WHERE item_id={id}", _c).ExecuteNonQuery();
            return null;
        };
        Assert.Equal(OpState.Done, (await Run(op)).State);
        var row = _items.GetById(id)!;
        Assert.Equal(50_000, row.Size);                                                              // not 1000
        Assert.Equal("LOCAL_MODIFIED", row.LocalState);
        Assert.Equal(1L, new SqliteCommand($"SELECT dirty FROM local_files WHERE item_id={id}", _c).ExecuteScalar());
    }

    [Fact] public async Task A_folder_trash_waits_until_the_moves_out_of_it_have_finished()
    {
        _gw.Seed("DF", "from", "ROOT", folder: true);
        var dir = _items.InsertLocal("a", _root, "from", true, "application/vnd.google-apps.folder"); _items.SetDriveIdentity(dir, "DF", null, null, null, 0);
        var other = _items.InsertLocal("a", _root, "x", false, "text/plain");
        var move = _ops.Enqueue("a", OpKind.Move, other, new JsonObject { ["oldParentItemId"] = dir });
        _ops.SetState(move, OpState.WaitRetry, "slow", _now.AddHours(1));                                         // the move is still waiting to run
        var trash = Enq(OpKind.Trash, dir, new JsonObject { ["driveId"] = "DF", ["waitFor"] = new JsonArray((JsonNode)move) });
        var first = await Run(trash);
        Assert.Equal(OpState.WaitRetry, first.State); Assert.False(_gw.Files["DF"].Trashed);
        _ops.SetState(move, OpState.Done); _now = _now.AddMinutes(1);
        Assert.Equal(OpState.Done, (await Run(trash)).State); Assert.True(_gw.Files["DF"].Trashed);
    }

    [Fact] public async Task A_saved_upload_session_for_a_different_size_is_discarded_not_resumed()
    {
        var (id, path) = NewLocalFile("rewritten.bin", Bytes(300_000));
        var op = Enq(OpKind.UploadNew, id);
        _ops.SetUploadSession(op.OpId, "https://www.googleapis.com/upload/drive/v3/files?upload_id=OLD", 0, 100_000);   // session from when the file was 100 KB
        var result = await Run(op);
        Assert.Equal(OpState.Done, result.State);
        Assert.Equal(1, _gw.Starts);                                               // a new session was started
        Assert.Equal(File.ReadAllBytes(path), _gw.Content[_items.GetById(id)!.DriveId!]);
    }

    [Fact] public async Task A_file_deleted_while_it_uploads_is_trashed_on_Drive_and_never_comes_back()
    {
        var (id, _) = NewLocalFile("gone.bin", Bytes(5000));
        var op = Enq(OpKind.UploadNew, id);
        _gw.Fail = call => { if (call == "chunk") { _items.DeleteRow(id); } return null; };   // the user deletes it mid-upload
        Assert.Equal(OpState.Done, (await Run(op)).State);
        var created = _gw.Files.Values.Single(f => f.Name == "gone.bin");
        Assert.True(created.Trashed);
        Assert.Null(_items.GetById(id));
    }

    [Fact] public async Task A_file_renamed_and_moved_while_it_uploads_gets_a_follow_up_move_so_Drive_matches()
    {
        var (id, _) = NewLocalFile("old.bin", Bytes(5000));
        var dirId = _items.InsertLocal("a", _root, "sub", true, "application/vnd.google-apps.folder");
        _gw.Seed("SUBDRIVE", "sub", "ROOT", folder: true); _items.SetDriveIdentity(dirId, "SUBDRIVE", null, null, null, 0);
        var op = Enq(OpKind.UploadNew, id);
        _gw.Fail = call => { if (call == "chunk") _items.Relocate(id, dirId, "new.bin"); return null; };
        Assert.Equal(OpState.Done, (await Run(op)).State);
        var follow = _ops.Live("a").Single(o => o.Kind == OpKind.Move);
        Assert.Equal(id, follow.ItemId);
        _gw.Fail = null;
        Assert.Equal(OpState.Done, (await Run(_ops.Get(follow.OpId)!)).State);
        var onDrive = _gw.Files[_items.GetById(id)!.DriveId!];
        Assert.Equal("new.bin", onDrive.Name); Assert.Contains("SUBDRIVE", onDrive.Parents);
    }

    [Fact] public async Task A_folder_deleted_while_it_is_being_created_is_trashed_on_Drive()
    {
        var dir = _items.InsertLocal("a", _root, "tmpdir", true, "application/vnd.google-apps.folder");
        var op = Enq(OpKind.CreateFolder, dir);
        _gw.Fail = call => { if (call == "createFolder") _items.DeleteRow(dir); return null; };
        Assert.Equal(OpState.Done, (await Run(op)).State);
        Assert.True(_gw.Files.Values.Single(f => f.Name == "tmpdir").Trashed);
    }

    [Fact] public async Task A_rejected_sign_in_keeps_the_op_waiting_and_never_fails_it()
    {
        var (id, _) = NewLocalFile("keep.bin", Bytes(5000));
        var op = Enq(OpKind.UploadNew, id);
        _gw.Fail = call => call == "start" ? new DriveException(RetryAction.NoRetryFail, 401, "authError", "Invalid Credentials") : null;
        var after = await Run(op);
        Assert.Equal(OpState.WaitRetry, after.State);
        Assert.Equal(0, after.Attempts);                                  // sign-in problems do not use up the retry budget
        Assert.Contains("sign in", after.LastError);
        _gw.Fail = null; _now = _now.AddMinutes(2);
        Assert.Equal(OpState.Done, (await Run(op)).State);                // after signing in again it simply continues
    }

    [Fact] public async Task An_unexpected_bug_retries_with_backoff_and_fails_visibly_after_five_attempts()
    {
        var (id, _) = NewLocalFile("bug.bin", Bytes(100));
        var op = Enq(OpKind.UploadNew, id);
        _gw.Fail = call => throw new InvalidOperationException("boom");
        for (var i = 0; i < 4; i++) { Assert.Equal(OpState.WaitRetry, (await Run(op)).State); _now = _now.AddHours(1); }
        var last = await Run(op);
        Assert.Equal(OpState.Failed, last.State); Assert.Contains("boom", last.LastError);
    }

    [Fact] public async Task Upload_over_daily_budget_waits_with_a_resume_time()
    {
        new SqliteCommand($"INSERT INTO upload_ledger(account_id,ts,bytes) VALUES('a',{_now.AddHours(-5).ToUnixTimeSeconds()},{739L * UploadBudget.Gb})", _c).ExecuteNonQuery();
        var (id, _) = NewLocalFile("a.bin", Bytes(2 * 1_000_000_000L > int.MaxValue ? 10 : 10));
        var op = Enq(OpKind.UploadNew, id);
        new SqliteCommand($"UPDATE local_files SET path=path WHERE item_id={id}", _c).ExecuteNonQuery();
        // make the file look huge to the budget check by using a tiny budget instead
        var ex = new OperationExecutor(_c, "a", _gw, new ExecutorOptions(DailyBudgetBytes: 739L * UploadBudget.Gb + 5), () => _now);
        var claimed = _ops.Claim("a", _now, false, false)!;
        await ex.RunAsync(claimed, default);
        var after = _ops.Get(op.OpId)!;
        Assert.Equal(OpState.WaitBudget, after.State);
        Assert.Equal(_now.AddHours(-5).AddHours(24).ToUnixTimeSeconds(), after.NextAttempt!.Value.ToUnixTimeSeconds());
    }

    [Fact] public async Task Storage_quota_exceeded_blocks_the_op()
    {
        var (id, _) = NewLocalFile("a.bin", Bytes(100));
        var op = Enq(OpKind.UploadNew, id);
        _gw.Fail = c => c == "start" ? new DriveException(RetryAction.BlockAccountFull, 403, "storageQuotaExceeded", "full") : null;
        Assert.Equal(OpState.Blocked, (await Run(op)).State);
    }

    [Fact] public async Task Corrupted_upload_is_retried_once_then_fails_and_keeps_staging()
    {
        var (id, path) = NewLocalFile("a.bin", Bytes(1000));
        var op = Enq(OpKind.UploadNew, id);
        _gw.CorruptMd5 = true;
        var after = await Run(op);
        Assert.Equal(OpState.Failed, after.State); Assert.Equal(2, _gw.Starts); Assert.True(File.Exists(path));
    }

    [Fact] public async Task Upload_waits_while_the_parent_folder_has_no_drive_id()
    {
        var folder = _items.InsertLocal("a", _root, "New", true, "x");
        var (id, _) = NewLocalFile("a.bin", Bytes(10), folder);
        var op = Enq(OpKind.UploadNew, id);
        Assert.Equal(OpState.WaitRetry, (await Run(op)).State);
    }

    [Fact] public async Task Create_folder_then_child_upload_end_to_end_in_queue_order()
    {
        var folder = _items.InsertLocal("a", _root, "Photos", true, "x");
        var mk = Enq(OpKind.CreateFolder, folder, new JsonObject { ["itemId"] = folder });
        var (id, _) = NewLocalFile("p.jpg", Bytes(50), folder);
        var up = Enq(OpKind.UploadNew, id, dep: mk.OpId);
        Assert.Equal(OpState.Done, (await Run(mk)).State);
        Assert.Equal(OpState.Done, (await Run(up)).State);
        var parentOnDrive = _gw.Files[_items.GetById(id)!.DriveId!].Parents[0];
        Assert.Equal(_items.GetById(folder)!.DriveId, parentOnDrive);
    }

    [Fact] public async Task Rename_move_and_trash_use_metadata_updates_only()
    {
        _gw.Seed("D1", "old.txt", "ROOT", Bytes(5)); _gw.Seed("P2", "dir", "ROOT", folder: true);
        var dir = _items.Insert(ItemRow.New("a", "P2", _root, "dir", true, null) with { ParentItemId = _root });
        var f = _items.Insert(ItemRow.New("a", "D1", _root, "old.txt", false, "text/plain", size: 5) with { ParentItemId = _root });
        _items.Relocate(f, dir, "new.txt");
        var mv = Enq(OpKind.Move, f, new JsonObject { ["oldParentItemId"] = _root });
        Assert.Equal(OpState.Done, (await Run(mv)).State);
        Assert.Contains(_gw.Calls, c => c == "update:D1:name=new.txt:add=P2:remove=ROOT:trashed=");
        var tr = Enq(OpKind.Trash, f, new JsonObject { ["driveId"] = "D1" });
        Assert.Equal(OpState.Done, (await Run(tr)).State);
        Assert.True(_gw.Files["D1"].Trashed);
        Assert.DoesNotContain(_gw.Calls, c => c.Contains("delete"));
    }

    [Fact] public async Task Cancelled_run_returns_the_op_to_pending_keeping_its_session()
    {
        var (id, _) = NewLocalFile("a.bin", Bytes(1_000_000));
        var op = Enq(OpKind.UploadNew, id);
        using var cts = new CancellationTokenSource();
        _gw.Fail = c => { if (c == "chunk") cts.Cancel(); return null; };
        var claimed = _ops.Claim("a", _now, false, false)!;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Exec().RunAsync(claimed, cts.Token));
        var after = _ops.Get(op.OpId)!;
        Assert.Equal(OpState.Pending, after.State); Assert.NotNull(after.UploadSessionUri);
    }
}

public sealed class RegressionTests
{
    // Found on the first real-account write test: a second UPLOAD_NEW for an already-uploaded item created a duplicate Drive file.
    [Fact] public async Task Upload_new_op_for_an_item_that_already_has_a_drive_id_updates_it_and_never_creates_a_second_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cvq-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        using var c = Database.Open(Path.Combine(dir, "t.db")); Database.Migrate(c);
        new SqliteCommand("INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES('a','a@x','a','u','ACTIVE',0,0)", c).ExecuteNonQuery();
        var items = new ItemRepository(c, "a"); var ops = new OperationRepository(c); var root = items.InsertRoot("ROOT", "a");
        var gw = new FakeGateway(); gw.Seed("ROOT", "My Drive", "x", folder: true);
        var data = new byte[500]; new Random(1).NextBytes(data);
        gw.Seed("D1", "a.bin", "ROOT", data, "r1");
        var id = items.Insert(ItemRow.New("a", "D1", root, "a.bin", false, "text/plain", size: 500, rev: "r1", version: 1) with { ParentItemId = root });
        var path = Path.Combine(dir, "s"); File.WriteAllBytes(path, data);
        new SqliteCommand($"INSERT INTO local_files(item_id,path,base_revision_id,dirty,last_write) VALUES({id},'{path}','r1',1,1)", c).ExecuteNonQuery();
        ops.Enqueue("a", OpKind.UploadNew, id, new JsonObject { ["itemId"] = id });
        var claimed = ops.Claim("a", DateTimeOffset.UtcNow, false, false)!;
        await new OperationExecutor(c, "a", gw).RunAsync(claimed, default);
        Assert.Equal("D1", items.GetById(id)!.DriveId);
        Assert.Equal(1, gw.Files.Values.Count(f => f.Name == "a.bin"));
        c.Dispose(); SqliteConnection.ClearAllPools(); try { Directory.Delete(dir, true); } catch { }
    }
}
