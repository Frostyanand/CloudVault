using System.Text.Json;
using CloudVault.Core.Data;
using CloudVault.Core.Google;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core.Index;

internal static class RowMap
{
    public static ItemRow ToRow(string accountId, DriveFile f, long? parentItemId) => ItemRow.New(
        accountId, f.Id, parentItemId, f.Name, f.IsFolder, f.MimeType, f.Size, f.Md5, f.HeadRevisionId, f.Version,
        f.CreatedTime, f.ModifiedTime, f.WebViewLink, f.ShortcutTargetId);
}

/// <summary>SQLite implementation of <see cref="IIndexStore"/> for one account. The caller wraps each page in a transaction.</summary>
public sealed class SqliteIndexStore(SqliteConnection c, string accountId, string rootDriveId, Action<long>? queueRedownload = null) : IIndexStore
{
    private readonly ItemRepository _items = new(c, accountId);
    public string RootDriveId => rootDriveId;
    /// <summary>Cache files whose rows were dropped; the cache layer deletes them once no handle uses them.</summary>
    public List<string> OrphanedCachePaths { get; } = [];

    public IndexedItem? GetByDriveId(string driveId)
    {
        var r = _items.GetByDriveId(driveId);
        if (r is null) return null;
        var parentDrive = r.ParentItemId is { } p ? _items.GetById(p)?.DriveId : null;
        return new IndexedItem(r.ItemId, driveId, parentDrive, r.DriveName, r.IsFolder, r.Version, r.HeadRevisionId, r.Trashed, r.LocalState);
    }

    private long ParentId(DriveFile f) =>
        _items.GetByDriveId(f.Parents.First())?.ItemId ?? throw new InvalidOperationException($"parent {f.Parents.First()} not indexed");

    public long Insert(DriveFile f) => _items.Insert(RowMap.ToRow(accountId, f, ParentId(f)));
    public void Update(long itemId, DriveFile f, bool keepLocalNameAndParent = false)
    {
        var row = RowMap.ToRow(accountId, f, ParentId(f));
        if (keepLocalNameAndParent && _items.GetById(itemId) is { } cur) row = row with { DriveName = cur.DriveName, ParentItemId = cur.ParentItemId };
        // unsent local writes are newer than anything Drive reports: keep their size and time (the echo of our own earlier upload must not shrink or grow the file)
        if (HasDirtyLocalFile(itemId) && _items.GetById(itemId) is { } dirty) row = row with { Size = dirty.Size, ModifiedTime = dirty.ModifiedTime };
        _items.Update(itemId, row);
    }

    public bool HasPendingMetadataOp(long itemId) => Scalar("SELECT count(*) FROM operations WHERE item_id=@i AND kind IN ('RENAME','MOVE') AND state IN ('PENDING','RUNNING','WAIT_RETRY','WAIT_BUDGET','BLOCKED')", ("@i", itemId)) is long n && n > 0;

    public HashSet<string> LiveDriveIds()
    {
        var set = new HashSet<string>();
        using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT drive_id FROM items WHERE account_id=@a AND drive_id IS NOT NULL AND trashed=0 AND parent_item_id IS NOT NULL"; cmd.Parameters.AddWithValue("@a", accountId);
        using var r = cmd.ExecuteReader(); while (r.Read()) set.Add(r.GetString(0));
        return set;
    }
    public void SetTrashed(long itemId) => _items.SetTrashed(itemId);

    private object? Scalar(string sql, params (string, object)[] ps)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v);
        return cmd.ExecuteScalar();
    }

    public bool HasDirtyLocalFile(long itemId) => Scalar("SELECT count(*) FROM local_files WHERE item_id=@i AND dirty=1", ("@i", itemId)) is long n && n > 0;

    public bool IsPinned(long itemId) => Scalar(
        "WITH RECURSIVE up(id) AS (SELECT @i UNION ALL SELECT i.parent_item_id FROM items i JOIN up ON i.item_id=up.id WHERE i.parent_item_id IS NOT NULL) " +
        "SELECT count(*) FROM pins WHERE item_id IN (SELECT id FROM up)", ("@i", itemId)) is long n && n > 0;

    public void RecordConflict(long itemId, ConflictReason reason)
    {
        Scalar("INSERT INTO conflicts(item_id,reason,detected_at) VALUES(@i,@r,@t)",
            ("@i", itemId), ("@r", reason == ConflictReason.RemoteChanged ? "REMOTE_CHANGED" : "REMOTE_DELETED"), ("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        Scalar("UPDATE items SET local_state='CONFLICT' WHERE item_id=@i", ("@i", itemId));
    }

    public void DropCache(long itemId)
    {
        if (Scalar("SELECT path FROM cache_files WHERE item_id=@i", ("@i", itemId)) is string path) OrphanedCachePaths.Add(path);
        Scalar("DELETE FROM cache_files WHERE item_id=@i", ("@i", itemId));
    }

    public void QueueRedownload(long itemId) => queueRedownload?.Invoke(itemId);
}

/// <summary>SQLite implementation of <see cref="ICrawlStore"/> (accounts.page_token/crawl_*, crawl_buffer).</summary>
public sealed class SqliteCrawlStore(SqliteConnection c, string accountId, string rootDriveId) : ICrawlStore
{

    private string? GetStr(string col)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = $"SELECT {col} FROM accounts WHERE account_id=@a"; cmd.Parameters.AddWithValue("@a", accountId);
        return cmd.ExecuteScalar() as string;
    }
    private void SetStr(string col, string? v)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = $"UPDATE accounts SET {col}=@v,updated_at=@t WHERE account_id=@a";
        cmd.Parameters.AddWithValue("@v", (object?)v ?? DBNull.Value); cmd.Parameters.AddWithValue("@a", accountId);
        cmd.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.ExecuteNonQuery();
    }

    public string? PageToken { get => GetStr("page_token"); set => SetStr("page_token", value); }
    public string? CrawlNextPage { get => GetStr("crawl_next_page"); set => SetStr("crawl_next_page", value); }
    public string CrawlState { get => GetStr("crawl_state") ?? "NONE"; set => SetStr("crawl_state", value); }

    public void AppendPage(IReadOnlyList<DriveFile> files, string? nextPage)
    {
        using var tx = c.BeginTransaction();
        foreach (var f in files)
        {
            using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR REPLACE INTO crawl_buffer(account_id,drive_id,parent_drive_id,json) VALUES(@a,@d,@p,@j)";
            cmd.Parameters.AddWithValue("@a", accountId); cmd.Parameters.AddWithValue("@d", f.Id);
            cmd.Parameters.AddWithValue("@p", (object?)f.Parents.FirstOrDefault() ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@j", JsonSerializer.Serialize(f));
            cmd.ExecuteNonQuery();
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx; cmd.CommandText = "UPDATE accounts SET crawl_next_page=@n WHERE account_id=@a";
            cmd.Parameters.AddWithValue("@n", (object?)nextPage ?? DBNull.Value); cmd.Parameters.AddWithValue("@a", accountId);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public IEnumerable<DriveFile> ReadBuffer()
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT json FROM crawl_buffer WHERE account_id=@a"; cmd.Parameters.AddWithValue("@a", accountId);
        using var r = cmd.ExecuteReader();
        while (r.Read()) yield return JsonSerializer.Deserialize<DriveFile>(r.GetString(0))!;
    }

    public void CommitTree(IReadOnlyList<DriveFile> ordered)
    {
        using var tx = c.BeginTransaction();
        var items = new ItemRepository(c, accountId);
        var root = items.GetByDriveId(rootDriveId);
        long rootId;
        if (root is null)
        {
            using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "SELECT label FROM accounts WHERE account_id=@a"; cmd.Parameters.AddWithValue("@a", accountId);
            rootId = items.InsertRoot(rootDriveId, (string)cmd.ExecuteScalar()!);
        }
        else rootId = root.ItemId;

        // on-demand listings made during the crawl already created some rows: upsert over them
        var rows = new List<(ItemRow, string)>();
        foreach (var f in ordered)
        {
            if (items.GetByDriveId(f.Id) is { } existing)
            {
                var parent = items.GetByDriveId(f.Parents.First())?.ItemId ?? rootId;
                items.Update(existing.ItemId, RowMap.ToRow(accountId, f, parent));
            }
            else rows.Add((RowMap.ToRow(accountId, f, null), f.Parents.First()));
        }
        items.InsertTree(rows, rootDriveId, rootId);

        foreach (var sql in new[] { "DELETE FROM crawl_buffer WHERE account_id=@a", "UPDATE accounts SET crawl_state='DONE',crawl_next_page=NULL,state='ACTIVE' WHERE account_id=@a" })
        {
            using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql; cmd.Parameters.AddWithValue("@a", accountId); cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
