using CloudVault.Core.Data;
using CloudVault.Core.Domain.Cache;
using Microsoft.Data.Sqlite;
using Xunit;
namespace CloudVault.Data.Tests;

public sealed class CacheRepositoryTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"cv-{Guid.NewGuid():N}.db");
    private readonly SqliteConnection _c; private readonly ItemRepository _items; private readonly CacheRepository _cache; private readonly long _root;
    public CacheRepositoryTests()
    {
        _c = Database.Open(_path); Database.Migrate(_c);
        new SqliteCommand("INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES('a','a@x','a','u','ACTIVE',0,0)", _c).ExecuteNonQuery();
        _items = new ItemRepository(_c, "a"); _cache = new CacheRepository(_c); _root = _items.InsertRoot("R", "a");
    }
    public void Dispose() { _c.Dispose(); SqliteConnection.ClearAllPools(); foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(f); }

    private long File_(string drive, string name, long parent, long size = 100, string rev = "r1") =>
        _items.Insert(ItemRow.New("a", drive, parent, name, false, "text/plain", size: size, rev: rev) with { ParentItemId = parent });
    private long Folder(string drive, string name, long parent) =>
        _items.Insert(ItemRow.New("a", drive, parent, name, true, null) with { ParentItemId = parent });

    [Fact] public void Block_maps_and_progress_survive_reopening()
    {
        var f = File_("1", "a", _root, 5L * 1024 * 1024);
        _cache.Upsert(f, "r1", @"Z:\c\a.bin", 5L * 1024 * 1024);
        var map = new BlockMap(5L * 1024 * 1024); map.Set(0); map.Set(3);
        _cache.SaveBlocks(f, map.ToChunks()); _cache.UpdateProgress(f, 2L * 1024 * 1024, false, false);
        var again = new CacheRepository(_c);
        var loaded = BlockMap.FromChunks(5L * 1024 * 1024, again.LoadBlocks(f));
        Assert.True(loaded.Has(0) && loaded.Has(3) && !loaded.Has(1));
        Assert.Equal(2L * 1024 * 1024, again.Get(f)!.BytesPresent);
    }

    [Fact] public void A_new_revision_resets_progress_for_that_file()
    {
        var f = File_("1", "a", _root);
        _cache.Upsert(f, "r1", "p1", 100); _cache.UpdateProgress(f, 100, true, true);
        _cache.Upsert(f, "r2", "p2", 100);
        var r = _cache.Get(f)!; Assert.Equal("r2", r.Revision); Assert.Equal(0, r.BytesPresent); Assert.False(r.Complete);
    }

    [Fact] public void Adopting_a_finished_upload_makes_a_complete_verified_cache_file()
    {
        var f = File_("1", "a", _root, 3_000_000);
        _cache.AdoptComplete(f, "r9", "p", 3_000_000);
        var r = _cache.Get(f)!; Assert.True(r.Complete && r.Verified); Assert.Equal(3_000_000, r.BytesPresent);
        Assert.True(BlockMap.FromChunks(3_000_000, _cache.LoadBlocks(f)).IsComplete);
    }

    [Fact] public void Delete_returns_the_path_and_cascades_blocks()
    {
        var f = File_("1", "a", _root); _cache.AdoptComplete(f, "r1", "the-path", 100);
        Assert.Equal("the-path", _cache.Delete(f)); Assert.Empty(_cache.LoadBlocks(f)); Assert.Null(_cache.Get(f));
    }

    [Fact] public void A_file_is_pinned_when_it_or_any_ancestor_is_pinned()
    {
        var d = Folder("d", "dir", _root); var sub = Folder("s", "sub", d); var f = File_("1", "a", sub); var other = File_("2", "b", _root);
        Assert.False(_cache.IsPinned(f));
        _cache.Pin(d, true);
        Assert.True(_cache.IsPinned(f)); Assert.True(_cache.IsPinned(sub)); Assert.False(_cache.IsPinned(other));
        _cache.Unpin(d); Assert.False(_cache.IsPinned(f));
    }

    [Fact] public void Pinned_files_needing_download_include_future_children_and_exclude_complete_ones()
    {
        var d = Folder("d", "dir", _root); var a = File_("1", "a", d, 10, "r1"); var b = File_("2", "b", d, 10, "r1");
        _cache.Pin(d, true);
        _cache.AdoptComplete(a, "r1", "pa", 10);
        Assert.Equal([b], _cache.PinnedNeedingDownload("a", 10).Select(x => x.ItemId));
        var late = File_("3", "late", d, 10, "r1");                              // arrives after the pin
        Assert.Contains(late, _cache.PinnedNeedingDownload("a", 10).Select(x => x.ItemId));
        _cache.AdoptComplete(a, "r0-stale", "pa", 10);                           // wrong revision no longer counts as downloaded
        Assert.Contains(a, _cache.PinnedNeedingDownload("a", 10).Select(x => x.ItemId));
    }

    [Fact] public void Bytes_to_download_counts_only_the_missing_part()
    {
        var d = Folder("d", "dir", _root); var a = File_("1", "a", d, 1000); File_("2", "b", d, 500);
        _cache.Upsert(a, "r1", "p", 1000); _cache.UpdateProgress(a, 400, false, false);
        Assert.Equal(600 + 500, _cache.BytesToDownloadUnder(d));
    }

    [Fact] public void Eviction_candidates_flag_pinned_and_dirty_files()
    {
        var a = File_("1", "a", _root); var b = File_("2", "b", _root); var c = File_("3", "c", _root);
        foreach (var f in new[] { a, b, c }) { _cache.Upsert(f, "r1", $"p{f}", 100); _cache.UpdateProgress(f, 100, true, true); }
        _cache.Pin(a, false);
        new SqliteCommand($"INSERT INTO local_files(item_id,path,dirty,last_write) VALUES({b},'x',1,0)", _c).ExecuteNonQuery();
        var cands = _cache.EvictionCandidates().ToDictionary(x => x.ItemId);
        Assert.True(cands[a].Pinned); Assert.True(cands[b].Dirty); Assert.False(cands[c].Pinned || cands[c].Dirty);
        var s = _cache.Sizes(); Assert.Equal((300L, 200L, 100L), (s.Total, s.Unpinned, s.Pinned));
    }
}
