using CloudVault.Core.Data;
using CloudVault.Core.Google;
using CloudVault.Core.Index;
using Microsoft.Data.Sqlite;
using Xunit;
namespace CloudVault.Index.Tests;

public sealed class SqliteEndToEndTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"cv-{Guid.NewGuid():N}.db");
    private readonly SqliteConnection _c;
    public SqliteEndToEndTests()
    {
        _c = Database.Open(_path); Database.Migrate(_c);
        using var cmd = _c.CreateCommand();
        cmd.CommandText = "INSERT INTO accounts(account_id,email,label,google_user_id,root_file_id,state,created_at,updated_at) VALUES('a','e@x','alex','u','ROOT','CRAWLING',0,0)";
        cmd.ExecuteNonQuery();
    }
    public void Dispose() { _c.Dispose(); SqliteConnection.ClearAllPools(); foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(f); }

    private static FakeDrive BigDrive(int folders, int filesPer)
    {
        var d = new FakeDrive { PageSize = 1000 };
        for (var i = 0; i < folders; i++)
        {
            d.Files[$"d{i}"] = F.Folder($"d{i}", $"dir{i}", "ROOT");
            for (var j = 0; j < filesPer; j++) d.Files[$"f{i}_{j}"] = F.File($"f{i}_{j}", j % 50 == 0 ? "dup.txt" : $"file{j}.txt", $"d{i}");
        }
        d.Files["foreign"] = F.File("foreign", "x", "someone-else");
        return d;
    }

    [Fact] public async Task Crawl_into_sqlite_matches_reference_count_and_reads_back()
    {
        var d = BigDrive(20, 500);                                  // 10,020 listed, 10,020 reachable (+ 1 foreign dropped)
        await new Indexer(d, new SqliteCrawlStore(_c, "a", "ROOT"), "ROOT").CrawlAsync(null, default);
        var repo = new ItemRepository(_c, "a");
        Assert.Equal(1 + 20 + 20 * 500, repo.CountAll());          // root + folders + files; "foreign" dropped
        var acct = new SqliteCommand("SELECT crawl_state||'/'||state||'/'||page_token FROM accounts", _c).ExecuteScalar();
        Assert.Equal("DONE/ACTIVE/tok-1", acct);
        var dir0 = repo.GetByDriveId("d0")!;
        Assert.Equal(500, repo.Children(dir0.ItemId, null, 1000).Count);
        Assert.Contains(repo.Children(dir0.ItemId, null, 1000), x => x.WinName == "dup (2).txt");
    }

    [Fact] public async Task Change_processor_applies_a_page_to_sqlite_in_one_transaction()
    {
        var d = new FakeDrive(); d.Files["d1"] = F.Folder("d1", "dir", "ROOT"); d.Files["f1"] = F.File("f1", "a.txt", "d1");
        await new Indexer(d, new SqliteCrawlStore(_c, "a", "ROOT"), "ROOT").CrawlAsync(null, default);

        var store = new SqliteIndexStore(_c, "a", "ROOT");
        using var tx = _c.BeginTransaction();
        var page = new ChangePage([
            new ChangeItem("f1", false, F.File("f1", "renamed.txt", "d1", 2, "r2"), DateTimeOffset.UtcNow),
            new ChangeItem("n1", false, F.File("n1", "new.txt", "ROOT"), DateTimeOffset.UtcNow),
        ], null, "tok-2");
        var res = await new ChangeProcessor(store, d).ApplyPageAsync(page, default);
        tx.Commit();

        var repo = new ItemRepository(_c, "a");
        Assert.Equal("renamed.txt", repo.GetByDriveId("f1")!.WinName);
        Assert.NotNull(repo.GetByDriveId("n1"));
        Assert.Equal(2, res.Applied);
    }

    [Fact] public async Task Dirty_file_conflict_is_recorded_in_sqlite()
    {
        var d = new FakeDrive(); d.Files["f1"] = F.File("f1", "a.txt", "ROOT", 1, "r1");
        await new Indexer(d, new SqliteCrawlStore(_c, "a", "ROOT"), "ROOT").CrawlAsync(null, default);
        var id = new ItemRepository(_c, "a").GetByDriveId("f1")!.ItemId;
        new SqliteCommand($"INSERT INTO local_files(item_id,path,dirty,last_write) VALUES({id},'x',1,0)", _c).ExecuteNonQuery();
        var res = await new ChangeProcessor(new SqliteIndexStore(_c, "a", "ROOT"), d)
            .ApplyPageAsync(new ChangePage([new ChangeItem("f1", false, F.File("f1", "a.txt", "ROOT", 2, "r2"), DateTimeOffset.UtcNow)], null, "t"), default);
        Assert.Single(res.Conflicts);
        Assert.Equal(1L, new SqliteCommand("SELECT count(*) FROM conflicts WHERE reason='REMOTE_CHANGED'", _c).ExecuteScalar());
        Assert.Equal("CONFLICT", new SqliteCommand($"SELECT local_state FROM items WHERE item_id={id}", _c).ExecuteScalar());
    }

    [Fact] public async Task A_remote_update_never_overwrites_the_size_of_a_file_with_unsent_local_writes()
    {
        // found by scripts/test_overwrite_race.py: the change feed's echo of our own upload reset the size of the newer local version
        var d = new FakeDrive(); d.Files["f1"] = F.File("f1", "a.txt", "ROOT", 1, "r1");
        await new Indexer(d, new SqliteCrawlStore(_c, "a", "ROOT"), "ROOT").CrawlAsync(null, default);
        var repo = new ItemRepository(_c, "a"); var id = repo.GetByDriveId("f1")!.ItemId;
        repo.SetSizeAndTime(id, 2_500_000, 777);                                             // the user wrote a bigger version
        new SqliteCommand($"INSERT INTO local_files(item_id,path,base_revision_id,dirty,last_write) VALUES({id},'x','r1',1,0)", _c).ExecuteNonQuery();
        var echo = F.File("f1", "a.txt", "ROOT", 2, "r1") with { Size = 5000 };               // Drive reports the older content (same revision, later version)
        await new ChangeProcessor(new SqliteIndexStore(_c, "a", "ROOT"), d)
            .ApplyPageAsync(new ChangePage([new ChangeItem("f1", false, echo, DateTimeOffset.UtcNow)], null, "t"), default);
        var row = repo.GetById(id)!;
        Assert.Equal(2_500_000, row.Size); Assert.Equal(777, row.ModifiedTime);
        Assert.Equal(2, row.Version);                                                        // Drive's identity still advances
    }
}
