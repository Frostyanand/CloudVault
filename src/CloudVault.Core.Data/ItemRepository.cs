using CloudVault.Core.Domain.Naming;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core.Data;

public sealed record ItemRow(
    long ItemId, string AccountId, string? DriveId, long? ParentItemId, string DriveName, string WinName,
    bool IsFolder, string Kind, string? MimeType, long Size, string? Md5, string? HeadRevisionId, long? Version,
    long? CreatedTime, long? ModifiedTime, string? WebViewLink, string? ShortcutTarget, bool Trashed, string LocalState)
{
    public static ItemRow New(string accountId, string driveId, long? parentItemId, string name, bool isFolder, string? mime,
        long size = 0, string? md5 = null, string? rev = null, long? version = null, DateTimeOffset? created = null,
        DateTimeOffset? modified = null, string? webViewLink = null, string? shortcutTarget = null) =>
        new(0, accountId, driveId, parentItemId, name, "", isFolder,
            isFolder ? "FOLDER" : mime == NameMapper.ShortcutMime ? "SHORTCUT" : NameMapper.IsGoogleNative(mime) ? "GOOGLE_DOC" : "FILE",
            mime, size, md5, rev, version, created?.ToFileTime(), modified?.ToFileTime(), webViewLink, shortcutTarget, false, "SYNCED");
}

/// <summary>SQLite access to <c>items</c> for one account. Window names are assigned here via <see cref="NameMapper"/> (spec 11).</summary>
public sealed class ItemRepository(SqliteConnection c, string accountId)
{
    private const string Cols = "item_id,account_id,drive_id,parent_item_id,drive_name,win_name,is_folder,kind,mime_type,size,md5,head_revision_id,version,created_time,modified_time,web_view_link,shortcut_target,trashed,local_state";

    private static ItemRow Read(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetInt64(3), r.GetString(4), r.GetString(5),
        r.GetInt64(6) != 0, r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8), r.GetInt64(9), r.IsDBNull(10) ? null : r.GetString(10),
        r.IsDBNull(11) ? null : r.GetString(11), r.IsDBNull(12) ? null : r.GetInt64(12), r.IsDBNull(13) ? null : r.GetInt64(13),
        r.IsDBNull(14) ? null : r.GetInt64(14), r.IsDBNull(15) ? null : r.GetString(15), r.IsDBNull(16) ? null : r.GetString(16),
        r.GetInt64(17) != 0, r.GetString(18));

    private SqliteCommand Cmd(string sql, params (string, object?)[] ps)
    {
        var cmd = c.CreateCommand(); cmd.CommandText = sql;
        foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        return cmd;
    }

    public ItemRow? GetById(long id)
    {
        using var cmd = Cmd($"SELECT {Cols} FROM items WHERE item_id=@i", ("@i", id));
        using var r = cmd.ExecuteReader();
        return r.Read() ? Read(r) : null;
    }

    public ItemRow? GetByDriveId(string driveId)
    {
        using var cmd = Cmd($"SELECT {Cols} FROM items WHERE account_id=@a AND drive_id=@d", ("@a", accountId), ("@d", driveId));
        using var r = cmd.ExecuteReader();
        return r.Read() ? Read(r) : null;
    }

    /// <summary>Creates the account root row (parent NULL, win_name = label).</summary>
    public long InsertRoot(string rootDriveId, string label)
    {
        using var cmd = Cmd("INSERT INTO items(account_id,drive_id,parent_item_id,drive_name,win_name,win_name_key,is_folder,kind,updated_at) VALUES(@a,@d,NULL,@n,@n,@k,1,'FOLDER',@t) RETURNING item_id",
            ("@a", accountId), ("@d", rootDriveId), ("@n", label), ("@k", NameMapper.Key(label)), ("@t", Now()));
        return (long)cmd.ExecuteScalar()!;
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private List<NameMapper.Sibling> Siblings(long parentId, long? excludeItemId = null)
    {
        var list = new List<NameMapper.Sibling>();
        using var cmd = Cmd("SELECT item_id,COALESCE(drive_id,'L'||item_id),drive_name,mime_type,is_folder,COALESCE(created_time,0),win_name FROM items WHERE parent_item_id=@p AND trashed=0 AND (@x IS NULL OR item_id<>@x)",
            ("@p", parentId), ("@x", excludeItemId));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new NameMapper.Sibling(r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetInt64(4) != 0, r.GetInt64(5), r.GetString(6)));
        return list;
    }

    private static string KeyOf(string driveIdOrLocal) => driveIdOrLocal;

    public long Insert(ItemRow row)
    {
        var win = NameFor(row, siblingsOf: row.ParentItemId);
        return InsertWithName(row, win);
    }

    private string NameFor(ItemRow row, long? siblingsOf, long? excluding = null)
    {
        var id = row.DriveId ?? "L" + Guid.NewGuid().ToString("N");
        var sibs = siblingsOf is { } p ? Siblings(p, excluding) : [];
        sibs.Add(new NameMapper.Sibling(id, row.DriveName, row.MimeType, row.IsFolder, row.CreatedTime ?? long.MaxValue, null));
        return NameMapper.AssignNames(sibs)[id];
    }

    private long InsertWithName(ItemRow r, string win)
    {
        using var cmd = Cmd("INSERT INTO items(account_id,drive_id,parent_item_id,drive_name,win_name,win_name_key,is_folder,kind,mime_type,size,md5,head_revision_id,version,created_time,modified_time,web_view_link,shortcut_target,trashed,local_state,updated_at) " +
            "VALUES(@a,@d,@p,@dn,@wn,@wk,@f,@k,@m,@s,@md5,@rev,@v,@ct,@mt,@w,@sc,0,@ls,@t) RETURNING item_id",
            ("@a", string.IsNullOrEmpty(r.AccountId) ? accountId : r.AccountId), ("@d", r.DriveId), ("@p", r.ParentItemId), ("@dn", r.DriveName), ("@wn", win), ("@wk", NameMapper.Key(win)),
            ("@f", r.IsFolder ? 1 : 0), ("@k", r.Kind), ("@m", r.MimeType), ("@s", r.Size), ("@md5", r.Md5), ("@rev", r.HeadRevisionId), ("@v", r.Version),
            ("@ct", r.CreatedTime), ("@mt", r.ModifiedTime), ("@w", r.WebViewLink), ("@sc", r.ShortcutTarget), ("@ls", r.LocalState), ("@t", Now()));
        return (long)cmd.ExecuteScalar()!;
    }

    /// <summary>
    /// Bulk insert for the first crawl. <paramref name="ordered"/> must list every parent before its children and carry
    /// <see cref="ItemRow.ParentItemId"/> = null; parents are resolved through <paramref name="parentDriveIdOf"/>.
    /// Names are assigned once per folder (oldest keeps the plain name).
    /// </summary>
    public int InsertTree(IReadOnlyList<(ItemRow Row, string ParentDriveId)> ordered, string rootDriveId, long rootItemId)
    {
        var idByDrive = new Dictionary<string, long> { [rootDriveId] = rootItemId };
        var groups = new List<(string Parent, List<ItemRow> Rows)>();
        var index = new Dictionary<string, int>();
        foreach (var (row, parent) in ordered)
        {
            if (!index.TryGetValue(parent, out var gi)) { index[parent] = gi = groups.Count; groups.Add((parent, [])); }
            groups[gi].Rows.Add(row);
        }
        var count = 0;
        // process in parent-first order: a group can run once its parent drive id is known
        var pending = new Queue<(string Parent, List<ItemRow> Rows)>(groups);
        var stalls = 0;
        while (pending.Count > 0)
        {
            var g = pending.Dequeue();
            if (!idByDrive.TryGetValue(g.Parent, out var parentId)) { pending.Enqueue(g); if (++stalls > pending.Count + 1) break; continue; }
            stalls = 0;
            var names = NameMapper.AssignNames(g.Rows.Select(r => new NameMapper.Sibling(r.DriveId!, r.DriveName, r.MimeType, r.IsFolder, r.CreatedTime ?? 0, null)));
            foreach (var r in g.Rows)
            {
                idByDrive[r.DriveId!] = InsertWithName(r with { ParentItemId = parentId }, names[r.DriveId!]);
                count++;
            }
        }
        return count;
    }

    public void Update(long itemId, ItemRow n)
    {
        var old = GetById(itemId) ?? throw new InvalidOperationException("no such item");
        var nameOrParentChanged = old.DriveName != n.DriveName || old.ParentItemId != n.ParentItemId || old.MimeType != n.MimeType;
        var win = nameOrParentChanged ? NameFor(n with { DriveId = old.DriveId }, n.ParentItemId, excluding: itemId) : old.WinName;
        using var cmd = Cmd("UPDATE items SET parent_item_id=@p,drive_name=@dn,win_name=@wn,win_name_key=@wk,mime_type=@m,size=@s,md5=@md5,head_revision_id=@rev,version=@v,created_time=@ct,modified_time=@mt,web_view_link=@w,shortcut_target=@sc,trashed=0,updated_at=@t WHERE item_id=@i",
            ("@p", n.ParentItemId), ("@dn", n.DriveName), ("@wn", win), ("@wk", NameMapper.Key(win)), ("@m", n.MimeType), ("@s", n.Size), ("@md5", n.Md5),
            ("@rev", n.HeadRevisionId), ("@v", n.Version), ("@ct", n.CreatedTime), ("@mt", n.ModifiedTime), ("@w", n.WebViewLink), ("@sc", n.ShortcutTarget), ("@t", Now()), ("@i", itemId));
        cmd.ExecuteNonQuery();
    }

    public void SetTrashed(long itemId)
    {
        using var cmd = Cmd("UPDATE items SET trashed=1,updated_at=@t WHERE item_id=@i OR item_id IN (WITH RECURSIVE d(id) AS (SELECT item_id FROM items WHERE parent_item_id=@i UNION ALL SELECT i.item_id FROM items i JOIN d ON i.parent_item_id=d.id) SELECT id FROM d)",
            ("@t", Now()), ("@i", itemId));
        cmd.ExecuteNonQuery();
    }

    /// <summary>ReadDirectory (spec 12.5): one page ordered by win_name_key. <paramref name="likePattern"/> is an SQL LIKE pattern or null.</summary>
    public List<ItemRow> Children(long parentId, string? afterKey, int limit, string? likePattern = null)
    {
        using var cmd = Cmd($"SELECT {Cols} FROM items WHERE parent_item_id=@p AND trashed=0 AND local_state<>'LOCAL_DELETED' AND (@after IS NULL OR win_name_key>@after) AND (@like IS NULL OR win_name_key LIKE @like ESCAPE '\\') ORDER BY win_name_key LIMIT @n",
            ("@p", parentId), ("@after", afterKey), ("@like", likePattern), ("@n", limit));
        var list = new List<ItemRow>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(Read(r));
        return list;
    }

    public ItemRow? Lookup(long parentId, string name)
    {
        using var cmd = Cmd($"SELECT {Cols} FROM items WHERE parent_item_id=@p AND win_name_key=@k AND trashed=0 AND local_state<>'LOCAL_DELETED'", ("@p", parentId), ("@k", NameMapper.Key(name)));
        using var r = cmd.ExecuteReader();
        return r.Read() ? Read(r) : null;
    }

    /// <summary>Account root folders visible under the virtual drive root (spec 11.4).</summary>
    public List<ItemRow> ListRoots(string? afterKey, int limit, string? likePattern = null)
    {
        using var cmd = Cmd($"SELECT {Cols} FROM items WHERE parent_item_id IS NULL AND trashed=0 AND account_id IN (SELECT account_id FROM accounts WHERE state NOT IN ('ADDING','DISCONNECTING')) AND (@after IS NULL OR win_name_key>@after) AND (@like IS NULL OR win_name_key LIKE @like ESCAPE '\\') ORDER BY win_name_key LIMIT @n",
            ("@after", afterKey), ("@like", likePattern), ("@n", limit));
        var list = new List<ItemRow>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(Read(r));
        return list;
    }

    public ItemRow? LookupRoot(string label)
    {
        using var cmd = Cmd($"SELECT {Cols} FROM items WHERE parent_item_id IS NULL AND win_name_key=@k AND trashed=0 AND account_id IN (SELECT account_id FROM accounts WHERE state NOT IN ('ADDING','DISCONNECTING'))", ("@k", NameMapper.Key(label)));
        using var r = cmd.ExecuteReader();
        return r.Read() ? Read(r) : null;
    }

    // ---- local (write path) mutations ----

    /// <summary>Insert an item created through the filesystem: name is exactly what the user typed, drive_id NULL.</summary>
    public long InsertLocal(string accountId, long parentItemId, string winName, bool isFolder, string mime, string localState = "LOCAL_NEW")
    {
        var row = ItemRow.New(accountId, null!, parentItemId, NameMapper.Decode(winName), isFolder, isFolder ? NameMapper.FolderMime : mime) with { DriveId = null, LocalState = localState };
        row = row with { CreatedTime = DateTimeOffset.UtcNow.ToFileTime(), ModifiedTime = DateTimeOffset.UtcNow.ToFileTime() };
        return InsertWithName(row, winName);
    }

    /// <summary>Rename and/or move. <paramref name="winName"/> is the exact Windows name; the Drive name is its decoding.</summary>
    public void Relocate(long itemId, long newParentId, string winName)
    {
        using var cmd = Cmd("UPDATE items SET parent_item_id=@p,drive_name=@dn,win_name=@wn,win_name_key=@wk,updated_at=@t WHERE item_id=@i",
            ("@p", newParentId), ("@dn", NameMapper.Decode(winName)), ("@wn", winName), ("@wk", NameMapper.Key(winName)), ("@t", Now()), ("@i", itemId));
        cmd.ExecuteNonQuery();
    }

    public void SetLocalState(long itemId, string state) { using var cmd = Cmd("UPDATE items SET local_state=@s,updated_at=@t WHERE item_id=@i", ("@s", state), ("@t", Now()), ("@i", itemId)); cmd.ExecuteNonQuery(); }
    public void SetSizeAndTime(long itemId, long size, long modifiedTime) { using var cmd = Cmd("UPDATE items SET size=@s,modified_time=@m,updated_at=@t WHERE item_id=@i", ("@s", size), ("@m", modifiedTime), ("@t", Now()), ("@i", itemId)); cmd.ExecuteNonQuery(); }
    public void SetModifiedTime(long itemId, long modifiedTime) { using var cmd = Cmd("UPDATE items SET modified_time=@m,updated_at=@t WHERE item_id=@i", ("@m", modifiedTime), ("@t", Now()), ("@i", itemId)); cmd.ExecuteNonQuery(); }

    /// <summary>Hide a deleted synced item immediately (listing excludes trashed rows; frees its name).</summary>
    /// <summary>Undo <see cref="HideDeleted"/> (a guarded move whose copy failed: the file comes back). Returns false when the name is taken now.</summary>
    public bool Unhide(long itemId)
    {
        try { using var cmd = Cmd("UPDATE items SET trashed=0,local_state='SYNCED',updated_at=@t WHERE item_id=@i AND local_state='LOCAL_DELETED'", ("@t", Now()), ("@i", itemId)); return cmd.ExecuteNonQuery() > 0; }
        catch (SqliteException) { return false; }
    }

    public void HideDeleted(long itemId) { using var cmd = Cmd("UPDATE items SET trashed=1,local_state='LOCAL_DELETED',updated_at=@t WHERE item_id=@i", ("@t", Now()), ("@i", itemId)); cmd.ExecuteNonQuery(); }

    /// <summary>Safe-save transfer (spec 14.2): the Drive identity moves from one item row to another; the source becomes local-only.</summary>
    public void TransferIdentity(long fromItemId, long toItemId)
    {
        var f = GetById(fromItemId)!;
        using (var cmd = Cmd("UPDATE items SET drive_id=NULL,local_state='LOCAL_NEW',updated_at=@t WHERE item_id=@i", ("@t", Now()), ("@i", fromItemId))) cmd.ExecuteNonQuery();
        using (var cmd = Cmd("UPDATE items SET drive_id=@d,head_revision_id=@r,version=@v,md5=@m,local_state='LOCAL_MODIFIED',updated_at=@t WHERE item_id=@i",
            ("@d", f.DriveId), ("@r", f.HeadRevisionId), ("@v", f.Version), ("@m", f.Md5), ("@t", Now()), ("@i", toItemId))) cmd.ExecuteNonQuery();
    }

    public void DeleteRow(long itemId)
    {
        using (var cmd = Cmd("DELETE FROM local_files WHERE item_id=@i", ("@i", itemId))) cmd.ExecuteNonQuery();
        using (var cmd = Cmd("DELETE FROM items WHERE item_id=@i", ("@i", itemId))) cmd.ExecuteNonQuery();
    }

    public void SetDriveIdentity(long itemId, string driveId, string? md5, string? rev, long? version, long size)
    {
        // After a crash the file may already exist on Drive and the change feed may already have inserted it as a second row.
        // The local row (it carries the queue ops and staging file) wins; the echo row is merged into it.
        using (var exists = Cmd("SELECT 1 FROM items WHERE item_id=@i", ("@i", itemId))) if (exists.ExecuteScalar() is null) return;   // the row was replaced (safe-save) while the operation ran; its identity now belongs to another row
        long? echo = null;
        using (var find = Cmd("SELECT item_id FROM items WHERE account_id=@a AND drive_id=@d AND item_id<>@i", ("@a", accountId), ("@d", driveId), ("@i", itemId)))
            if (find.ExecuteScalar() is long e) echo = e;
        if (echo is { } dup)
        {
            using (var kids = Cmd("UPDATE items SET parent_item_id=@n WHERE parent_item_id=@o", ("@n", itemId), ("@o", dup))) kids.ExecuteNonQuery();
            foreach (var table in new[] { "cache_blocks", "cache_files", "pins", "local_files" })
                using (var del = Cmd($"DELETE FROM {table} WHERE item_id=@o", ("@o", dup))) del.ExecuteNonQuery();
            using (var del = Cmd("DELETE FROM items WHERE item_id=@o", ("@o", dup))) del.ExecuteNonQuery();
        }
        using var cmd = Cmd("UPDATE items SET drive_id=@d,md5=@m,head_revision_id=@r,version=@v,size=@s,local_state='SYNCED',updated_at=@t WHERE item_id=@i",
            ("@d", driveId), ("@m", md5), ("@r", rev), ("@v", version), ("@s", size), ("@t", Now()), ("@i", itemId));
        cmd.ExecuteNonQuery();
    }

    /// <summary>Windows path of an item under the drive root, e.g. \label\folder\file.txt (spec 11.4).</summary>
    public string? PathOf(long itemId)
    {
        var parts = new List<string>();
        for (var cur = GetById(itemId); cur is not null; cur = cur.ParentItemId is { } p ? GetById(p) : null) parts.Add(cur.WinName);
        if (parts.Count == 0) return null;
        parts.Reverse();
        return "\\" + string.Join("\\", parts);
    }

    public long CountAll(bool includeTrashed = false)
    {
        using var cmd = Cmd("SELECT count(*) FROM items WHERE account_id=@a AND (@t=1 OR trashed=0)", ("@a", accountId), ("@t", includeTrashed ? 1 : 0));
        return (long)cmd.ExecuteScalar()!;
    }
}
