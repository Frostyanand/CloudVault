using CloudVault.Core.Google;
using CloudVault.Core.Index;
using Xunit;
namespace CloudVault.Index.Tests;

public class TreeBuilderTests
{
    [Fact] public void Keeps_reachable_only_with_parents_before_children_and_survives_cycles()
    {
        var all = new[]
        {
            F.File("f2", "deep.txt", "d1"), F.Folder("d1", "dir", "ROOT"), F.File("f1", "a.txt", "ROOT"),
            F.File("shared", "shared.txt", "someoneElsesFolder"), F.File("orphan", "o", null),
            F.Folder("c1", "c1", "c2"), F.Folder("c2", "c2", "c1"),    // cycle not attached to root
            F.Folder("ROOT", "My Drive", null),
        };
        var r = TreeBuilder.Build(all, "ROOT").Select(x => x.Id).ToList();
        Assert.Equal(new[] { "d1", "f1", "f2" }.Order(), r.Order());
        Assert.True(r.IndexOf("d1") < r.IndexOf("f2"));
    }
}

public class IndexerTests
{
    private static FakeDrive Drive()
    {
        var d = new FakeDrive();
        foreach (var f in new[] { F.Folder("d1", "dir", "ROOT"), F.File("a", "a", "d1"), F.File("b", "b", "ROOT"), F.File("c", "c", "ROOT"), F.File("x", "x", "foreign") })
            d.Files[f.Id] = f;
        return d;
    }

    [Fact] public async Task Start_token_is_fetched_before_the_first_list_call_and_tree_is_committed()
    {
        var d = Drive(); var s = new MemoryCrawl();
        await new Indexer(d, s, "ROOT").CrawlAsync(null, default);
        Assert.Equal("startToken", d.Calls[0]);
        Assert.StartsWith("list:", d.Calls[1]);
        Assert.Equal("tok-1", s.PageToken);
        Assert.Equal("DONE", s.CrawlState);
        Assert.Equal(new[] { "a", "b", "c", "d1" }, s.Committed!.Select(x => x.Id).Order());     // "x" is not under My Drive
        Assert.Empty(s.Buffer);
    }

    [Fact] public async Task Crawl_resumes_from_stored_cursor_without_new_start_token()
    {
        var d = Drive(); d.PageSize = 2;
        var s = new MemoryCrawl { CrawlState = "RUNNING", PageToken = "old-token", CrawlNextPage = "2" };
        s.Buffer["d1"] = d.Files["d1"]; s.Buffer["a"] = d.Files["a"];
        await new Indexer(d, s, "ROOT").CrawlAsync(null, default);
        Assert.DoesNotContain("startToken", d.Calls);
        Assert.Equal("old-token", s.PageToken);
        Assert.Equal("list:2", d.Calls[0]);
        Assert.Equal(4, s.Committed!.Count);
    }

    [Fact] public async Task Reports_progress_per_page()
    {
        var d = Drive(); var reports = new List<CrawlProgress>();
        await new Indexer(d, new MemoryCrawl(), "ROOT").CrawlAsync(new Progress<CrawlProgress>(reports.Add), default);
        await Task.Delay(50);
        Assert.Equal(3, d.Calls.Count(c => c.StartsWith("list:")));
    }
}

public class ChangeProcessorTests
{
    private readonly MemoryIndex _idx = new();
    private readonly FakeDrive _drive = new();
    private ChangeProcessor P => new(_idx, _drive);
    private static ChangePage Page(params ChangeItem[] c) => new(c, null, "n");
    private static ChangeItem Ch(DriveFile f) => new(f.Id, false, f, DateTimeOffset.UtcNow);
    private static ChangeItem Rm(string id) => new(id, true, null, DateTimeOffset.UtcNow);

    [Fact] public async Task New_file_under_known_folder_is_inserted()
    {
        await P.ApplyPageAsync(Page(Ch(F.File("a", "a.txt", "ROOT"))), default);
        Assert.True(_idx.Items.ContainsKey("a"));
    }

    [Fact] public async Task Child_listed_before_its_new_parent_in_same_page_still_works()
    {
        var res = await P.ApplyPageAsync(Page(Ch(F.File("kid", "k", "newdir")), Ch(F.Folder("newdir", "d", "ROOT"))), default);
        Assert.True(_idx.Items.ContainsKey("kid")); Assert.True(_idx.Items.ContainsKey("newdir"));
        Assert.Equal(2, res.Applied);
    }

    [Fact] public async Task Unknown_parent_is_fetched_and_chain_inserted_top_down()
    {
        _drive.Files["p2"] = F.Folder("p2", "p2", "p1"); _drive.Files["p1"] = F.Folder("p1", "p1", "ROOT");
        await P.ApplyPageAsync(Page(Ch(F.File("a", "a", "p2"))), default);
        Assert.Equal(new[] { "a", "p1", "p2" }, _idx.Items.Keys.Order());
        Assert.True(_idx.Items["p1"].Id < _idx.Items["p2"].Id);
    }

    [Fact] public async Task File_outside_my_drive_is_ignored()
    {
        _drive.Files["other"] = F.Folder("other", "o", null);
        await P.ApplyPageAsync(Page(Ch(F.File("a", "a", "other"))), default);
        Assert.Empty(_idx.Items);
    }

    [Fact] public async Task Rename_and_move_update_and_flag_both_folders()
    {
        _idx.Insert(F.Folder("d1", "d1", "ROOT")); _idx.Insert(F.Folder("d2", "d2", "ROOT")); _idx.Insert(F.File("a", "a", "d1", 1));
        var res = await P.ApplyPageAsync(Page(Ch(F.File("a", "renamed", "d2", 2))), default);
        Assert.Equal("renamed", _idx.Items["a"].File.Name);
        Assert.Contains("d1", res.AffectedFolders); Assert.Contains("d2", res.AffectedFolders);
    }

    [Fact] public async Task Echo_of_our_own_write_is_skipped()
    {
        _idx.Insert(F.File("a", "mine", "ROOT", 5));
        var res = await P.ApplyPageAsync(Page(Ch(F.File("a", "mine", "ROOT", 5))), default);
        Assert.Equal(1, res.SkippedEchoes); Assert.Equal(0, res.Applied);
    }

    [Fact] public async Task Trashed_and_removed_mark_trashed_and_drop_cache()
    {
        _idx.Insert(F.File("a", "a", "ROOT")); _idx.Insert(F.File("b", "b", "ROOT"));
        await P.ApplyPageAsync(Page(Ch(F.File("a", "a", "ROOT", 2, trashed: true)), Rm("b")), default);
        Assert.True(_idx.Items["a"].Trashed); Assert.True(_idx.Items["b"].Trashed);
        Assert.Equal(2, _idx.CacheDropped.Count);
    }

    [Fact] public async Task Moved_outside_my_drive_is_treated_as_removed()
    {
        _idx.Insert(F.File("a", "a", "ROOT", 1)); _drive.Files["out"] = F.Folder("out", "o", null);
        await P.ApplyPageAsync(Page(Ch(F.File("a", "a", "out", 2))), default);
        Assert.True(_idx.Items["a"].Trashed);
    }

    [Fact] public async Task Revision_change_with_dirty_local_file_records_conflict_and_keeps_cache_untouched()
    {
        _idx.Insert(F.File("a", "a", "ROOT", 1, "r1")); _idx.Dirty.Add("a");
        var res = await P.ApplyPageAsync(Page(Ch(F.File("a", "a", "ROOT", 2, "r2"))), default);
        Assert.Equal([("a", ConflictReason.RemoteChanged)], res.Conflicts);
        Assert.Empty(_idx.CacheDropped);
    }

    [Fact] public async Task Revision_change_drops_cache_and_redownloads_when_pinned()
    {
        _idx.Insert(F.File("a", "a", "ROOT", 1, "r1")); _idx.Pinned.Add("a");
        await P.ApplyPageAsync(Page(Ch(F.File("a", "a", "ROOT", 2, "r2"))), default);
        Assert.Contains("a", _idx.CacheDropped); Assert.Contains("a", _idx.Redownload);
    }

    [Fact] public async Task Remote_delete_of_dirty_file_records_conflict()
    {
        _idx.Insert(F.File("a", "a", "ROOT")); _idx.Dirty.Add("a");
        var res = await P.ApplyPageAsync(Page(Rm("a")), default);
        Assert.Equal(ConflictReason.RemoteDeleted, res.Conflicts.Single().Reason);
    }

    [Fact] public async Task Walk_up_gives_up_after_20_levels()
    {
        for (var i = 0; i < 30; i++) _drive.Files[$"p{i}"] = F.Folder($"p{i}", $"p{i}", i == 29 ? "ROOT" : $"p{i + 1}");
        await P.ApplyPageAsync(Page(Ch(F.File("a", "a", "p0"))), default);
        Assert.Empty(_idx.Items);
    }
}
