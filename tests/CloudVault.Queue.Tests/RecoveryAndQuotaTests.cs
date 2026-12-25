using System.Text.Json.Nodes;
using CloudVault.Core.Data;
using CloudVault.Core.Domain.Queue;
using CloudVault.Core.Queue;
using Microsoft.Data.Sqlite;
using Xunit;
namespace CloudVault.Queue.Tests;

public sealed class RecoveryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cvr-" + Guid.NewGuid().ToString("N"));
    private string Db => Path.Combine(_dir, "cloudvault.db");
    private string Backups => Path.Combine(_dir, "backup");
    private string Staging => Path.Combine(_dir, "staging");
    public RecoveryTests() { Directory.CreateDirectory(_dir); Directory.CreateDirectory(Staging); }
    public void Dispose() { SqliteConnection.ClearAllPools(); try { Directory.Delete(_dir, true); } catch { } }

    private static void Acct(SqliteConnection c) => new SqliteCommand("INSERT OR IGNORE INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES('a','a@x','a','u','ACTIVE',0,0)", c).ExecuteNonQuery();

    [Fact] public void Running_ops_reset_dirty_files_requeue_orphans_move_and_lost_copies_become_conflicts()
    {
        var o = StartupRecovery.OpenDatabase(Db, Backups); var c = o.Connection; Acct(c);
        var items = new ItemRepository(c, "a"); var root = items.InsertRoot("ROOT", "a");
        long Mk(string n) => items.InsertLocal("a", root, n, false, "text/plain");
        var a = Mk("dirty.txt"); var b = Mk("lost.txt"); var cl = Mk("clean-stale.txt");
        var pa = Path.Combine(Staging, "a.bin"); File.WriteAllText(pa, "data");
        var pb = Path.Combine(Staging, "gone.bin"); var pc = Path.Combine(Staging, "gone2.bin");
        foreach (var (id, p, dirty) in new[] { (a, pa, 1), (b, pb, 1), (cl, pc, 0) })
            new SqliteCommand($"INSERT INTO local_files(item_id,path,dirty,last_write) VALUES({id},'{p}',{dirty},0)", c).ExecuteNonQuery();
        File.WriteAllText(Path.Combine(Staging, "mystery.bin"), "who knows");
        var ops = new OperationRepository(c);
        var running = ops.Enqueue("a", OpKind.Trash, items.InsertLocal("a", root, "t.txt", false, "x"), new JsonObject { ["driveId"] = "X" });
        ops.SetState(running, OpState.Running);

        var rep = StartupRecovery.Recover(c, Staging);

        Assert.Equal(1, rep.OpsReset); Assert.Equal(OpState.Pending, ops.Get(running)!.State);
        Assert.Equal(1, rep.UploadsRequeued); Assert.Contains(ops.Live("a"), x => x.ItemId == a && x.Kind == OpKind.UploadNew);
        Assert.Equal(1, rep.OrphanStagingFiles); Assert.Single(Directory.GetFiles(Path.Combine(Staging, "recovered")));
        Assert.True(File.Exists(Path.Combine(Path.Combine(Staging, "recovered"), Directory.GetFiles(Path.Combine(Staging, "recovered"))[0])));
        Assert.Equal(1, rep.LostLocalCopies); Assert.Equal("CONFLICT", items.GetById(b)!.LocalState);
        Assert.Equal(1L, new SqliteCommand("SELECT count(*) FROM conflicts WHERE reason='LOCAL_COPY_LOST'", c).ExecuteScalar());
        Assert.Equal(1, rep.StaleLocalRows);
        Assert.True(File.Exists(pa));                                          // staging is never deleted
        c.Dispose();
    }

    [Fact] public void A_finished_upload_that_left_its_staging_copy_behind_is_cleaned_up()
    {
        var o = StartupRecovery.OpenDatabase(Db, Backups); var c = o.Connection; Acct(c);
        var items = new ItemRepository(c, "a"); var root = items.InsertRoot("ROOT", "a");
        long Mk(string n) => items.InsertLocal("a", root, n, false, "application/zip");
        var done = Mk("done.zip"); var changed = Mk("changed.zip"); var live = Mk("live.zip"); var dirty = Mk("dirty.zip");
        string Stage(long id, string rev, int d)
        {
            var p = Path.Combine(Staging, $"{id}.bin"); File.WriteAllText(p, "data");
            new SqliteCommand($"INSERT INTO local_files(item_id,path,base_revision_id,dirty,open_handles,last_write) VALUES({id},'{p}','{rev}',{d},0,0)", c).ExecuteNonQuery();
            return p;
        }
        foreach (var id in new[] { done, changed, live, dirty }) items.SetDriveIdentity(id, "drv" + id, "md5", "r1", 1, 4);
        var pDone = Stage(done, "r1", 0); var pChanged = Stage(changed, "r0", 0); var pLive = Stage(live, "r1", 0); var pDirty = Stage(dirty, "r1", 1);
        new OperationRepository(c).Enqueue("a", OpKind.UploadUpdate, live, new JsonObject { ["itemId"] = live, ["size"] = 4 });

        var rep = StartupRecovery.Recover(c, Staging);

        Assert.Equal(1, rep.FinishedStagingRemoved);
        Assert.False(File.Exists(pDone)); Assert.Equal(0L, new SqliteCommand($"SELECT count(*) FROM local_files WHERE item_id={done}", c).ExecuteScalar());
        Assert.True(File.Exists(pChanged));   // not the revision Drive has: could be unsent work
        Assert.True(File.Exists(pLive));      // an upload is still queued for it
        Assert.True(File.Exists(pDirty));     // unsent local changes are never deleted
        c.Dispose();
    }

    [Fact] public void Recovery_is_idempotent()
    {
        var o = StartupRecovery.OpenDatabase(Db, Backups); var c = o.Connection; Acct(c);
        var first = StartupRecovery.Recover(c, Staging); var second = StartupRecovery.Recover(c, Staging);
        Assert.Equal(0, second.OrphanStagingFiles + second.UploadsRequeued + second.LostLocalCopies);
        c.Dispose();
    }

    [Fact] public void Backup_keeps_only_the_newest_three()
    {
        var o = StartupRecovery.OpenDatabase(Db, Backups); var c = o.Connection; Acct(c);
        for (var i = 0; i < 5; i++) { StartupRecovery.Backup(c, Backups); Thread.Sleep(5); }
        Assert.Equal(3, Directory.GetFiles(Backups, "cloudvault-*.db").Length);
        c.Dispose();
    }

    [Fact] public void A_corrupted_database_is_kept_aside_and_the_latest_backup_restored()
    {
        var o = StartupRecovery.OpenDatabase(Db, Backups); var c = o.Connection; Acct(c);
        StartupRecovery.Backup(c, Backups); c.Dispose(); SqliteConnection.ClearAllPools();
        File.WriteAllBytes(Db, new byte[4096].Select((_, i) => (byte)(i * 31 + 7)).ToArray());          // garbage
        foreach (var e in new[] { "-wal", "-shm" }) if (File.Exists(Db + e)) File.Delete(Db + e);

        var r = StartupRecovery.OpenDatabase(Db, Backups);
        Assert.True(r.Restored); Assert.False(r.StartedEmpty); Assert.NotNull(r.CorruptCopy); Assert.True(File.Exists(r.CorruptCopy));
        Assert.Equal(1L, new SqliteCommand("SELECT count(*) FROM accounts", r.Connection).ExecuteScalar());
        r.Connection.Dispose();
    }

    [Fact] public void Corruption_with_no_backup_starts_empty_so_a_recrawl_can_rebuild()
    {
        File.WriteAllBytes(Db, new byte[4096].Select((_, i) => (byte)(i * 13 + 5)).ToArray());
        var r = StartupRecovery.OpenDatabase(Db, Backups);
        Assert.True(r.StartedEmpty); Assert.Equal(0L, new SqliteCommand("SELECT count(*) FROM accounts", r.Connection).ExecuteScalar());
        r.Connection.Dispose();
    }

    [Fact] public void A_deleted_database_just_starts_fresh()
    {
        var r = StartupRecovery.OpenDatabase(Db, Backups);
        Assert.False(r.Restored); Assert.False(r.StartedEmpty); r.Connection.Dispose();
    }
}

public sealed class QuotaTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"cv-{Guid.NewGuid():N}.db");
    private readonly SqliteConnection _c;
    public QuotaTests() { _c = Database.Open(_path); Database.Migrate(_c); new SqliteCommand("INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES('a','a@x','a','u','ACTIVE',0,0)", _c).ExecuteNonQuery(); }
    public void Dispose() { _c.Dispose(); SqliteConnection.ClearAllPools(); foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(f); }

    [Fact] public async Task Refresh_writes_all_four_numbers_and_unblocks_full_account_ops()
    {
        var items = new ItemRepository(_c, "a"); var root = items.InsertRoot("R", "a"); var ops = new OperationRepository(_c);
        var op = ops.Enqueue("a", OpKind.UploadNew, items.InsertLocal("a", root, "x.bin", false, "x"), new JsonObject { ["itemId"] = 1 });
        ops.SetState(op, OpState.Blocked, "full");
        var gw = new FakeGateway { About = new("a@x", "p", "A", 5000, 1000, 600, 100) };
        var a = await new QuotaService(_c, "a", gw).RefreshAsync(default);
        Assert.Equal((5000L, 1000L, 600L, 100L), (a.Limit, a.Usage, a.UsageInDrive, a.UsageInDriveTrash));
        using var r = new SqliteCommand("SELECT quota_limit,quota_usage,quota_drive,quota_trash FROM accounts", _c).ExecuteReader(); r.Read();
        Assert.Equal([5000L, 1000L, 600L, 100L], new[] { r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3) });
        Assert.Equal(OpState.Pending, ops.Get(op)!.State);
    }

    [Fact] public async Task A_really_full_account_stays_blocked()
    {
        var items = new ItemRepository(_c, "a"); var root = items.InsertRoot("R", "a"); var ops = new OperationRepository(_c);
        var op = ops.Enqueue("a", OpKind.UploadNew, items.InsertLocal("a", root, "x.bin", false, "x"), new JsonObject { ["itemId"] = 1 });
        ops.SetState(op, OpState.Blocked, "full");
        await new QuotaService(_c, "a", new FakeGateway { About = new("a@x", "p", "A", 1000, 1000, 1000, 0) }).RefreshAsync(default);
        Assert.Equal(OpState.Blocked, ops.Get(op)!.State);
    }

    [Fact] public void Refresh_is_also_due_after_one_gigabyte_of_traffic()
    {
        var q = new QuotaService(_c, "a", new FakeGateway());
        Assert.False(q.NoteBytes(400_000_000)); Assert.False(q.NoteBytes(400_000_000)); Assert.True(q.NoteBytes(300_000_000));
    }
}
