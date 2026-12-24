using CloudVault.Core.Data;
using Microsoft.Data.Sqlite;
using Xunit;
namespace CloudVault.Data.Tests;

public sealed class SchemaTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"cv-{Guid.NewGuid():N}.db");
    private readonly SqliteConnection _c;
    public SchemaTests() { _c = Database.Open(_path); Database.Migrate(_c); }
    public void Dispose() { _c.Dispose(); SqliteConnection.ClearAllPools(); foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(f); }

    private object? Q(string sql, params (string, object)[] ps)
    {
        using var cmd = _c.CreateCommand(); cmd.CommandText = sql;
        foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v);
        return cmd.ExecuteScalar();
    }

    [Fact] public void Migration_sets_user_version_and_is_idempotent()
    {
        Assert.Equal(4, Database.Migrate(_c));
        Assert.Equal(4L, Q("PRAGMA user_version"));
    }

    [Fact] public void The_once_a_second_progress_queries_use_an_index_not_a_table_scan()
    {
        foreach (var sql in new[] {
            "SELECT COALESCE(SUM(bytes_done),0) FROM operations WHERE state='RUNNING' AND kind IN ('UPLOAD_NEW','UPLOAD_UPDATE')",
            "SELECT op_id,bytes_done,bytes_total FROM operations WHERE state='RUNNING' AND bytes_total>0" })
        {
            using var cmd = _c.CreateCommand(); cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
            using var r = cmd.ExecuteReader(); var plan = "";
            while (r.Read()) plan += r.GetString(3) + ";";
            Assert.DoesNotContain("SCAN operations;", plan + ";");
            Assert.Contains("ix_ops_running", plan);
        }
    }

    [Fact] public void Pragmas_applied()
    {
        Assert.Equal("wal", Q("PRAGMA journal_mode"));
        Assert.Equal(1L, Q("PRAGMA foreign_keys"));
        Assert.Equal(5000L, Q("PRAGMA busy_timeout"));
    }

    [Fact] public void All_spec_tables_exist()
    {
        foreach (var t in new[] { "accounts", "items", "cache_files", "cache_blocks", "local_files", "pins", "operations", "conflicts", "upload_ledger", "history", "settings", "crawl_buffer" })
            Assert.Equal(1L, Q("SELECT count(*) FROM sqlite_master WHERE type='table' AND name=@n", ("@n", t)));
    }

    private void Acct() => Q("INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES('a','e@x','e','u','ACTIVE',0,0)");
    private void Item(long? parent, string key, int trashed = 0) =>
        Q("INSERT INTO items(account_id,parent_item_id,drive_name,win_name,win_name_key,is_folder,kind,trashed,updated_at) VALUES('a',@p,'n','n',@k,0,'FILE',@t,0)",
            ("@p", (object?)parent ?? DBNull.Value), ("@k", key), ("@t", trashed));

    [Fact] public void Same_win_name_in_one_folder_is_rejected_but_trashed_is_allowed()
    {
        Acct(); Item(null, "ROOT"); 
        Item(1, "A"); Item(1, "A", trashed: 1);
        Assert.Throws<SqliteException>(() => Item(1, "A"));
    }

    [Fact] public void Item_ids_are_never_reused()
    {
        Acct(); Item(null, "R"); Item(1, "A");
        Q("DELETE FROM items WHERE item_id=2");
        Item(1, "B");
        Assert.Equal(3L, Q("SELECT max(item_id) FROM items"));
    }

    [Fact] public void Deleting_account_cascades_to_items() 
    {
        Acct(); Item(null, "R");
        Q("DELETE FROM accounts WHERE account_id='a'");
        Assert.Equal(0L, Q("SELECT count(*) FROM items"));
    }

    [Fact] public void Quick_check_ok() => Assert.True(Database.QuickCheckOk(_c));
}

public sealed class SyncControlTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"cv-{Guid.NewGuid():N}.db");
    private readonly SqliteConnection _c;
    public SyncControlTests()
    {
        _c = Database.Open(_path); Database.Migrate(_c);
        foreach (var a in new[] { "a", "b" }) new SqliteCommand($"INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES('{a}','{a}@x','{a}','u{a}','ACTIVE',0,0)", _c).ExecuteNonQuery();
    }
    public void Dispose() { _c.Dispose(); SqliteConnection.ClearAllPools(); foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(f); }

    [Fact] public void Global_pause_pauses_every_account_and_resume_restores_them()
    {
        var s = new SyncControl(_c);
        Assert.False(s.IsPaused("a"));
        s.SetGlobalPaused(true); Assert.True(s.IsPaused("a")); Assert.True(s.IsPaused("b"));
        s.SetGlobalPaused(false); Assert.False(s.IsPaused("a"));
    }

    [Fact] public void Per_account_pause_leaves_the_others_running()
    {
        var s = new SyncControl(_c);
        s.SetAccountPaused("a", true);
        Assert.True(s.IsPaused("a")); Assert.False(s.IsPaused("b"));
    }

    [Fact] public void State_change_touches_only_that_account()
    {
        var s = new SyncControl(_c);
        s.SetState("a", "AUTH_REQUIRED", "invalid_grant");
        Assert.Equal("AUTH_REQUIRED", new SqliteCommand("SELECT state FROM accounts WHERE account_id='a'", _c).ExecuteScalar());
        Assert.Equal("ACTIVE", new SqliteCommand("SELECT state FROM accounts WHERE account_id='b'", _c).ExecuteScalar());
    }
}
