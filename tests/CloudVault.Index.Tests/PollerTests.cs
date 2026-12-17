using CloudVault.Core.Data;
using CloudVault.Core.Google;
using CloudVault.Core.Index;
using Microsoft.Data.Sqlite;
using Xunit;
namespace CloudVault.Index.Tests;

public sealed class PollerTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"cv-{Guid.NewGuid():N}.db");
    private readonly SqliteConnection _c;
    private readonly FakeDrive _d = new() { PageSize = 1000 };
    private readonly ItemRepository _repo;

    public PollerTests()
    {
        _c = Database.Open(_path); Database.Migrate(_c);
        new SqliteCommand("INSERT INTO accounts(account_id,email,label,google_user_id,root_file_id,state,created_at,updated_at) VALUES('a','e@x','alex','u','ROOT','CRAWLING',0,0)", _c).ExecuteNonQuery();
        _repo = new ItemRepository(_c, "a");
        foreach (var f in new[] { F.Folder("d1", "dir", "ROOT"), F.File("f1", "a.txt", "d1"), F.File("f2", "b.txt", "ROOT") }) _d.Files[f.Id] = f;
        new Indexer(_d, new SqliteCrawlStore(_c, "a", "ROOT"), "ROOT").CrawlAsync(null, default).GetAwaiter().GetResult();
    }
    public void Dispose() { _c.Dispose(); SqliteConnection.ClearAllPools(); foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(f); }

    private ChangePoller Poller() => new(_c, "a", "ROOT", _d);
    private string Token() => (string)new SqliteCommand("SELECT page_token FROM accounts", _c).ExecuteScalar()!;
    private static ChangeItem Ch(DriveFile f) => new(f.Id, false, f, DateTimeOffset.UtcNow);

    [Fact] public async Task One_page_is_applied_and_the_token_advances_in_the_same_commit()
    {
        _d.ChangePages["tok-1"] = new ChangePage([Ch(F.File("n1", "new.txt", "ROOT")), Ch(F.File("f2", "renamed.txt", "ROOT", 2, "r2"))], null, "tok-2");
        FoldersChangedProbe.Reset();
        var p = Poller(); p.FoldersChanged = FoldersChangedProbe.Record;
        var res = await p.PollOnceAsync(default);
        Assert.Equal(2, res.Applied); Assert.Equal("tok-2", Token());
        Assert.NotNull(_repo.GetByDriveId("n1")); Assert.Equal("renamed.txt", _repo.GetByDriveId("f2")!.WinName);
        Assert.Contains("ROOT", FoldersChangedProbe.Folders);
    }

    [Fact] public async Task Multiple_pages_are_followed_until_a_new_start_token()
    {
        _d.ChangePages["tok-1"] = new ChangePage([Ch(F.File("n1", "one.txt", "ROOT"))], "p2", null);
        _d.ChangePages["p2"] = new ChangePage([Ch(F.File("n2", "two.txt", "ROOT"))], null, "tok-3");
        var res = await Poller().PollOnceAsync(default);
        Assert.Equal(2, res.Pages); Assert.Equal("tok-3", Token());
        Assert.NotNull(_repo.GetByDriveId("n2"));
    }

    [Fact] public async Task A_failure_in_the_middle_of_a_page_applies_nothing_and_keeps_the_old_token()
    {
        _d.ChangePages["tok-1"] = new ChangePage([Ch(F.File("good", "good.txt", "ROOT")), Ch(F.File("bad", "bad.txt", "missing-parent"))], null, "tok-2");
        _d.Fail = true;
        await Assert.ThrowsAnyAsync<Exception>(() => Poller().PollOnceAsync(default));
        Assert.Equal("tok-1", Token()); Assert.Null(_repo.GetByDriveId("good"));
    }

    [Fact] public async Task A_rejected_token_triggers_a_reconcile_that_ends_equal_to_a_fresh_crawl()
    {
        _d.Files["new1"] = F.File("new1", "added-on-web.txt", "d1");
        _d.Files.Remove("f2");
        _d.Files["f1"] = F.File("f1", "renamed-on-web.txt", "d1", 2, "r2");
        _d.StartToken = "fresh-token";
        _d.BadTokens.Add("tok-1");
        var res = await Poller().PollOnceAsync(default);
        Assert.True(res.Reconciled); Assert.Equal("fresh-token", Token());

        var expected = TreeBuilder.Build(_d.Files.Values, "ROOT").Select(f => f.Id).Order().ToList();
        var actual = new SqliteIndexStore(_c, "a", "ROOT").LiveDriveIds().Order().ToList();
        Assert.Equal(expected, actual);
        Assert.Equal("renamed-on-web.txt", _repo.GetByDriveId("f1")!.WinName);
    }

    [Fact] public async Task Local_pending_rename_wins_over_a_remote_rename()
    {
        var id = _repo.GetByDriveId("f2")!.ItemId;
        new SqliteCommand($"UPDATE items SET drive_name='mine.txt',win_name='mine.txt',win_name_key='MINE.TXT' WHERE item_id={id}", _c).ExecuteNonQuery();
        new SqliteCommand($"INSERT INTO operations(account_id,kind,item_id,payload,state,idempotency_key,created_at,updated_at) VALUES('a','RENAME',{id},'{{}}','PENDING','k',0,0)", _c).ExecuteNonQuery();
        _d.ChangePages["tok-1"] = new ChangePage([Ch(F.File("f2", "theirs.txt", "ROOT", 2, "r1"))], null, "tok-2");
        await Poller().PollOnceAsync(default);
        Assert.Equal("mine.txt", _repo.GetById(id)!.DriveName);
    }

    [Fact] public async Task Locally_deleted_item_is_not_resurrected_by_a_remote_update()
    {
        var id = _repo.GetByDriveId("f2")!.ItemId;
        _repo.HideDeleted(id);
        _d.ChangePages["tok-1"] = new ChangePage([Ch(F.File("f2", "b.txt", "ROOT", 2, "r2"))], null, "tok-2");
        await Poller().PollOnceAsync(default);
        Assert.True(_repo.GetById(id)!.Trashed);
    }

    [Fact] public async Task Remote_trash_hides_the_item_and_a_remote_move_is_applied()
    {
        _d.ChangePages["tok-1"] = new ChangePage([Ch(F.File("f1", "a.txt", "ROOT", 2, "r1")), Ch(F.File("f2", "b.txt", "ROOT", 2, "r1", trashed: true))], null, "tok-2");
        await Poller().PollOnceAsync(default);
        var f1 = _repo.GetByDriveId("f1")!; Assert.Equal(_repo.GetByDriveId("ROOT")!.ItemId, f1.ParentItemId);
        Assert.True(_repo.GetByDriveId("f2")!.Trashed);
    }
}

static class FoldersChangedProbe
{
    public static HashSet<string> Folders = [];
    public static void Reset() => Folders = [];
    public static void Record(IReadOnlyCollection<string> f) { foreach (var x in f) Folders.Add(x); }
}
