using CloudVault.Core.Domain.Cache;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core.Data;

public sealed record CacheRow(long ItemId, string Revision, string Path, long Size, long BytesPresent, bool Complete, bool Verified, long LastAccess, long AccessCount);

/// <summary>cache_files / cache_blocks / pins (spec 7, 13, 17).</summary>
public sealed class CacheRepository(SqliteConnection c)
{
    private SqliteCommand Cmd(string sql, params (string, object?)[] ps)
    { var cmd = c.CreateCommand(); cmd.CommandText = sql; foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value); return cmd; }
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private const string Cols = "item_id,head_revision_id,path,size,bytes_present,complete,verified,last_access,access_count";
    private static CacheRow Read(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5) != 0, r.GetInt64(6) != 0, r.GetInt64(7), r.GetInt64(8));

    public CacheRow? Get(long itemId)
    {
        using var cmd = Cmd($"SELECT {Cols} FROM cache_files WHERE item_id=@i", ("@i", itemId));
        using var r = cmd.ExecuteReader(); return r.Read() ? Read(r) : null;
    }

    public List<CacheRow> All()
    {
        using var cmd = Cmd($"SELECT {Cols} FROM cache_files"); var l = new List<CacheRow>();
        using var r = cmd.ExecuteReader(); while (r.Read()) l.Add(Read(r)); return l;
    }

    /// <summary>Create or replace the row for this item and revision (an older revision's row is replaced).</summary>
    public void Upsert(long itemId, string revision, string path, long size)
    {
        using var cmd = Cmd("INSERT INTO cache_files(item_id,head_revision_id,path,size,bytes_present,complete,verified,last_access,access_count) VALUES(@i,@r,@p,@s,0,0,0,@t,0) " +
                            "ON CONFLICT(item_id) DO UPDATE SET head_revision_id=@r,path=@p,size=@s,bytes_present=CASE WHEN head_revision_id=@r THEN bytes_present ELSE 0 END,complete=CASE WHEN head_revision_id=@r THEN complete ELSE 0 END,verified=CASE WHEN head_revision_id=@r THEN verified ELSE 0 END",
            ("@i", itemId), ("@r", revision), ("@p", path), ("@s", size), ("@t", Now()));
        cmd.ExecuteNonQuery();
    }

    public void UpdateProgress(long itemId, long bytesPresent, bool complete, bool verified)
    {
        using var cmd = Cmd("UPDATE cache_files SET bytes_present=@b,complete=@c,verified=@v WHERE item_id=@i", ("@b", bytesPresent), ("@c", complete ? 1 : 0), ("@v", verified ? 1 : 0), ("@i", itemId));
        cmd.ExecuteNonQuery();
    }

    public void Touch(long itemId) { using var cmd = Cmd("UPDATE cache_files SET last_access=@t,access_count=access_count+1 WHERE item_id=@i", ("@t", Now()), ("@i", itemId)); cmd.ExecuteNonQuery(); }

    public void SaveBlocks(long itemId, IReadOnlyDictionary<int, byte[]> chunks)
    {
        using var tx = c.BeginTransaction();
        foreach (var (no, bmp) in chunks)
        {
            using var cmd = Cmd("INSERT INTO cache_blocks(item_id,chunk_no,bitmap) VALUES(@i,@n,@b) ON CONFLICT(item_id,chunk_no) DO UPDATE SET bitmap=@b", ("@i", itemId), ("@n", no), ("@b", bmp));
            cmd.Transaction = tx; cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public List<(int ChunkNo, byte[] Bitmap)> LoadBlocks(long itemId)
    {
        using var cmd = Cmd("SELECT chunk_no,bitmap FROM cache_blocks WHERE item_id=@i ORDER BY chunk_no", ("@i", itemId));
        var l = new List<(int, byte[])>(); using var r = cmd.ExecuteReader();
        while (r.Read()) l.Add((r.GetInt32(0), (byte[])r["bitmap"]));
        return l;
    }

    /// <summary>Deletes the row (blocks cascade) and returns the file path so the caller can delete the file.</summary>
    public string? Delete(long itemId)
    {
        var row = Get(itemId); if (row is null) return null;
        using var cmd = Cmd("DELETE FROM cache_files WHERE item_id=@i", ("@i", itemId)); cmd.ExecuteNonQuery();
        return row.Path;
    }

    /// <summary>A file that was just uploaded: its staging copy becomes a complete, verified cache file (spec 14.4).</summary>
    public void AdoptComplete(long itemId, string revision, string path, long size)
    {
        Upsert(itemId, revision, path, size);
        var map = new BlockMap(size);
        for (long b = 0; b < map.TotalBlocks; b++) map.Set(b);
        SaveBlocks(itemId, map.ToChunks());
        UpdateProgress(itemId, size, complete: true, verified: true);
    }

    // ---- pinning ----

    private const string PinnedCte = "WITH RECURSIVE pinned(id) AS (SELECT item_id FROM pins UNION SELECT i.item_id FROM items i JOIN pinned p ON i.parent_item_id=p.id)";

    public bool IsPinned(long itemId)
    {
        using var cmd = Cmd(PinnedCte + " SELECT count(*) FROM pinned WHERE id=@i", ("@i", itemId));
        // a file is pinned if it or any ancestor has a pin row
        using var anc = Cmd("WITH RECURSIVE up(id) AS (SELECT @i UNION ALL SELECT i.parent_item_id FROM items i JOIN up ON i.item_id=up.id WHERE i.parent_item_id IS NOT NULL) SELECT count(*) FROM pins WHERE item_id IN (SELECT id FROM up)", ("@i", itemId));
        return (long)anc.ExecuteScalar()! > 0;
    }

    public void Pin(long itemId, bool recursive)
    {
        using var cmd = Cmd("INSERT INTO pins(item_id,recursive,created_at) VALUES(@i,@r,@t) ON CONFLICT(item_id) DO UPDATE SET recursive=@r", ("@i", itemId), ("@r", recursive ? 1 : 0), ("@t", Now()));
        cmd.ExecuteNonQuery();
    }

    public void Unpin(long itemId) { using var cmd = Cmd("DELETE FROM pins WHERE item_id=@i", ("@i", itemId)); cmd.ExecuteNonQuery(); }

    public List<(long ItemId, bool Recursive, long CreatedAt)> Pins()
    {
        using var cmd = Cmd("SELECT item_id,recursive,created_at FROM pins ORDER BY pin_id"); var l = new List<(long, bool, long)>();
        using var r = cmd.ExecuteReader(); while (r.Read()) l.Add((r.GetInt64(0), r.GetInt64(1) != 0, r.GetInt64(2))); return l;
    }

    /// <summary>Pinned downloadable files whose cache is missing or incomplete, with the info needed to fetch them.</summary>
    public List<ItemRow> PinnedNeedingDownload(string accountId, int limit)
    {
        using var cmd = Cmd(PinnedCte + @" SELECT i.item_id FROM items i WHERE i.account_id=@a AND i.is_folder=0 AND i.trashed=0 AND i.kind='FILE' AND i.drive_id IS NOT NULL AND i.size>0
            AND i.item_id IN (SELECT id FROM pinned) AND i.local_state NOT IN ('LOCAL_DELETED')
            AND NOT EXISTS (SELECT 1 FROM cache_files f WHERE f.item_id=i.item_id AND f.complete=1 AND f.head_revision_id=i.head_revision_id AND f.verified=1)
            ORDER BY i.item_id LIMIT @n", ("@a", accountId), ("@n", limit));
        var ids = new List<long>(); using (var r = cmd.ExecuteReader()) while (r.Read()) ids.Add(r.GetInt64(0));
        var repo = new ItemRepository(c, accountId);
        return ids.Select(id => repo.GetById(id)!).ToList();
    }

    /// <summary>Total bytes still to download for everything under a path (for the pin dialog, spec 17.1).</summary>
    public long BytesToDownloadUnder(long itemId)
    {
        using var cmd = Cmd("WITH RECURSIVE t(id) AS (SELECT @i UNION SELECT i.item_id FROM items i JOIN t ON i.parent_item_id=t.id WHERE i.trashed=0) " +
            "SELECT COALESCE(SUM(i.size - COALESCE((SELECT f.bytes_present FROM cache_files f WHERE f.item_id=i.item_id AND f.head_revision_id=i.head_revision_id),0)),0) FROM items i WHERE i.item_id IN (SELECT id FROM t) AND i.is_folder=0 AND i.kind='FILE'", ("@i", itemId));
        return (long)cmd.ExecuteScalar()!;
    }

    /// <summary>The item and every descendant (for pin/unpin/free-up on a folder).</summary>
    public List<long> Subtree(long itemId)
    {
        using var cmd = Cmd("WITH RECURSIVE t(id) AS (SELECT @i UNION SELECT i.item_id FROM items i JOIN t ON i.parent_item_id=t.id) SELECT id FROM t", ("@i", itemId));
        var l = new List<long>(); using var r = cmd.ExecuteReader(); while (r.Read()) l.Add(r.GetInt64(0)); return l;
    }

    public (long Total, long Cached) PinProgress(long itemId)
    {
        using var cmd = Cmd("WITH RECURSIVE t(id) AS (SELECT @i UNION SELECT i.item_id FROM items i JOIN t ON i.parent_item_id=t.id WHERE i.trashed=0) " +
            "SELECT COALESCE(SUM(i.size),0), COALESCE(SUM(f.bytes_present),0) FROM items i LEFT JOIN cache_files f ON f.item_id=i.item_id AND f.head_revision_id=i.head_revision_id WHERE i.item_id IN (SELECT id FROM t) AND i.is_folder=0 AND i.kind='FILE'", ("@i", itemId));
        using var r = cmd.ExecuteReader(); r.Read(); return (r.GetInt64(0), r.GetInt64(1));
    }

    // ---- eviction inputs ----

    public List<EvictCandidate> EvictionCandidates()
    {
        using var cmd = Cmd(PinnedCte + @" SELECT f.item_id,f.bytes_present,f.last_access,
              f.item_id IN (SELECT id FROM pinned) AS pinned,
              EXISTS(SELECT 1 FROM local_files l WHERE l.item_id=f.item_id) AS dirty,
              COALESCE((SELECT l.open_handles FROM local_files l WHERE l.item_id=f.item_id),0) AS handles
            FROM cache_files f");
        var l = new List<EvictCandidate>(); using var r = cmd.ExecuteReader();
        while (r.Read()) l.Add(new EvictCandidate(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3) != 0, r.GetInt64(4) != 0, r.GetInt32(5)));
        return l;
    }

    public (long Total, long Unpinned, long Pinned) Sizes()
    {
        var all = EvictionCandidates();
        return (all.Sum(x => x.Bytes), all.Where(x => !x.Pinned).Sum(x => x.Bytes), all.Where(x => x.Pinned).Sum(x => x.Bytes));
    }
}
