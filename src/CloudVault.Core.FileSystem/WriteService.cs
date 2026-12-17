using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CloudVault.Core.Data;
using CloudVault.Core.Domain.Naming;
using CloudVault.Core.Domain.Queue;
using CloudVault.Core.Domain.SafeSave;
using Fsp;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core.FileSystem;

public sealed class WriteException(int ntStatus, string message) : Exception(message)
{
    public int NtStatus { get; } = ntStatus;
}

public sealed record WriteOptions(
    string StagingDir,
    TimeSpan Debounce, TimeSpan HoldWindow, TimeSpan OrphanSurvive,
    string[] TempPatterns, string[] NeverCreate)
{
    public static readonly string[] DefaultTemp = ["~$*", "~*.tmp", "*.tmp", ".~lock.*#", "*.swp", "*.swx", "*.crdownload", "*.part", "*.partial", "*.!ut"];
    public static readonly string[] DefaultNever = ["Thumbs.db", "desktop.ini", "ehthumbs.db", "$RECYCLE.BIN", "System Volume Information"];
    public static WriteOptions Defaults(string stagingDir) => new(stagingDir, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60), DefaultTemp, DefaultNever);
}

/// <summary>
/// Everything the filesystem does to change data (spec 12.5, 14, 16). Writes go to local staging first;
/// remote changes are rows in the durable operation queue. This class never calls Google.
/// </summary>
public sealed class WriteService : IDisposable
{
    /// <summary>Debug trace of rename/replace/delete decisions (names are logged only at Debug level).</summary>
    public Action<string>? Trace { get; set; }
    private readonly SqliteConnection _c;
    private readonly WriteOptions _o;
    private readonly IFileDataProvider _data;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ItemRepository _items;
    private readonly OperationRepository _ops;
    private readonly SafeSaveDetector _det;
    private readonly LocalOnlyTracker _tracker;
    private readonly Regex[] _temp;
    private readonly HashSet<string> _never;
    private readonly Dictionary<long, long> _heldOp = new();
    private readonly Dictionary<long, FileStream> _streams = new();
    private readonly Dictionary<long, int> _handles = new();
    private readonly object _gate = new();

    public WriteService(SqliteConnection c, string accountIdForRepo, WriteOptions o, IFileDataProvider data, Func<DateTimeOffset>? clock = null)
    {
        _c = c; _o = o; _data = data; _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _items = new ItemRepository(c, accountIdForRepo); _ops = new OperationRepository(c);
        _det = new SafeSaveDetector(o.HoldWindow, _clock); _tracker = new LocalOnlyTracker(o.OrphanSurvive, _clock);
        _temp = o.TempPatterns.Select(Glob).ToArray();
        _never = new HashSet<string>(o.NeverCreate, StringComparer.OrdinalIgnoreCase);
        Directory.CreateDirectory(o.StagingDir);
    }

    private static Regex Glob(string g) => new("^" + Regex.Escape(g).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public bool IsTempName(string name) => _temp.Any(r => r.IsMatch(name));
    private long NowS => _clock().ToUnixTimeSeconds();
    private static long FileTimeNow() => DateTimeOffset.UtcNow.ToFileTime();

    // ---------- local_files helpers ----------

    private sealed record Local(long ItemId, string Path, string? BaseRev, bool Dirty, int Handles, long LastWrite);

    private Local? GetLocal(long itemId)
    {
        using var cmd = _c.CreateCommand(); cmd.CommandText = "SELECT item_id,path,base_revision_id,dirty,open_handles,last_write FROM local_files WHERE item_id=@i"; cmd.Parameters.AddWithValue("@i", itemId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new Local(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt64(3) != 0, r.GetInt32(4), r.GetInt64(5)) : null;
    }

    private void Sql(string sql, params (string, object?)[] ps)
    { using var cmd = _c.CreateCommand(); cmd.CommandText = sql; foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value); cmd.ExecuteNonQuery(); }

    private Local EnsureLocal(long itemId, string? baseRev, bool dirty)
    {
        if (GetLocal(itemId) is { } l) return l;
        var path = Path.Combine(_o.StagingDir, Guid.NewGuid().ToString("N") + ".bin");
        File.Create(path).Dispose();
        Sql("INSERT INTO local_files(item_id,path,base_revision_id,dirty,open_handles,last_write) VALUES(@i,@p,@r,@d,0,@t)",
            ("@i", itemId), ("@p", path), ("@r", baseRev), ("@d", dirty ? 1 : 0), ("@t", NowS));
        return GetLocal(itemId)!;
    }

    private FileStream Stream(Local l)
    {
        if (_streams.TryGetValue(l.ItemId, out var s)) return s;
        return _streams[l.ItemId] = new FileStream(l.Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
    }

    private void DropStaging(long itemId)
    {
        if (_streams.Remove(itemId, out var s)) s.Dispose();
        var l = GetLocal(itemId);
        if (l is null) return;
        try { File.Delete(l.Path); } catch (IOException) { }
        Sql("DELETE FROM local_files WHERE item_id=@i", ("@i", itemId));
    }

    private ItemRow Row(long id) => _items.GetById(id) ?? throw new WriteException(FileSystemBase.STATUS_OBJECT_NAME_NOT_FOUND, "item vanished");

    // ---------- handles ----------

    public void Opened(long itemId) { lock (_gate) { _handles[itemId] = _handles.GetValueOrDefault(itemId) + 1; _tracker.HandleOpened(itemId); Sql("UPDATE local_files SET open_handles=open_handles+1 WHERE item_id=@i", ("@i", itemId)); } }

    public void Closed(long itemId)
    {
        lock (_gate)
        {
            var n = _handles.GetValueOrDefault(itemId) - 1;
            if (n <= 0) { _handles.Remove(itemId); _tracker.HandleClosedLast(itemId); if (_streams.Remove(itemId, out var s)) s.Dispose(); } else _handles[itemId] = n;
            Sql("UPDATE local_files SET open_handles=MAX(0,open_handles-1) WHERE item_id=@i", ("@i", itemId));
        }
    }

    // ---------- create ----------

    public ItemRow CreateItem(ItemRow parent, string winName, bool isFolder)
    {
        lock (_gate)
        {
            if (_never.Contains(winName)) throw new WriteException(FileSystemBase.STATUS_ACCESS_DENIED, "name is never stored");
            if (_items.Lookup(parent.ItemId, winName) is not null) throw new WriteException(FileSystemBase.STATUS_OBJECT_NAME_COLLISION, "exists");
            var account = parent.AccountId;
            var id = _items.InsertLocal(account, parent.ItemId, winName, isFolder, MimeFor(winName));
            if (isFolder)
            {
                _ops.Enqueue(account, OpKind.CreateFolder, id, new JsonObject { ["itemId"] = id }, dependsOn: _ops.LiveCreateOpFor(account, parent.ItemId));
                return Row(id);
            }
            EnsureLocal(id, null, dirty: true);
            if (IsTempName(winName)) _tracker.Track(id, handleOpen: true);
            if (_det.OnNameTaken(id, parent.ItemId, NameMapper.Key(winName)) is { } t) ApplyTransfer(t, id);
            return Row(id);
        }
    }

    private static string MimeFor(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".txt" => "text/plain", ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".pdf" => "application/pdf", ".mp4" => "video/mp4",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document", ".zip" => "application/zip", _ => "application/octet-stream",
    };

    // ---------- content ----------

    /// <summary>Staging bytes if this item has a local copy; null when reads should go through the cache.</summary>
    public int? ReadStaging(long itemId, long offset, Span<byte> buffer)
    {
        lock (_gate)
        {
            var l = GetLocal(itemId); if (l is null) return null;
            var s = Stream(l);
            s.Position = offset;
            var total = 0;
            while (total < buffer.Length) { var n = s.Read(buffer[total..]); if (n == 0) break; total += n; }
            return total;
        }
    }

    public bool HasStaging(long itemId) { lock (_gate) return GetLocal(itemId) is not null; }

    /// <summary>First write to a synced file: copy it down into staging (spec 12.5 Write).</summary>
    private Local Materialise(ItemRow item, bool empty)
    {
        if (GetLocal(item.ItemId) is { } l) return l;
        var local = EnsureLocal(item.ItemId, item.HeadRevisionId, dirty: false);
        if (!empty && item.DriveId is not null && item.Size > 0)
        {
            var s = Stream(local);
            var buf = new byte[1024 * 1024];
            for (long off = 0; off < item.Size;)
            {
                var n = _data.Read(item, off, buf.AsSpan(0, (int)Math.Min(buf.Length, item.Size - off)));
                if (n <= 0) throw new WriteException(FileSystemBase.STATUS_IO_DEVICE_ERROR, "could not stage file");
                s.Position = off; s.Write(buf, 0, n); off += n;
            }
            s.Flush();
        }
        return local;
    }

    public int Write(ItemRow item, long offset, ReadOnlySpan<byte> data, bool toEnd)
    {
        lock (_gate)
        {
            if (item.Kind is "GOOGLE_DOC" or "SHORTCUT") throw new WriteException(FileSystemBase.STATUS_ACCESS_DENIED, "read-only");
            var l = Materialise(item, empty: false);
            var s = Stream(l);
            if (toEnd) offset = s.Length;
            s.Position = offset; s.Write(data); s.Flush();
            MarkDirty(item, s.Length);
            return data.Length;
        }
    }

    public void SetSize(ItemRow item, long newSize)
    {
        lock (_gate)
        {
            var l = Materialise(item, empty: newSize == 0);
            var s = Stream(l); s.SetLength(newSize); s.Flush();
            MarkDirty(item, newSize);
        }
    }

    /// <summary>Overwrite: truncate to zero without downloading.</summary>
    public void Truncate(ItemRow item)
    {
        lock (_gate)
        {
            var l = GetLocal(item.ItemId) ?? Materialise(item, empty: true);
            var s = Stream(l); s.SetLength(0); s.Flush();
            MarkDirty(item, 0);
        }
    }

    private void MarkDirty(ItemRow item, long size)
    {
        Sql("UPDATE local_files SET dirty=1,last_write=@t WHERE item_id=@i", ("@t", NowS), ("@i", item.ItemId));
        _items.SetSizeAndTime(item.ItemId, size, FileTimeNow());
        if (item.LocalState == "SYNCED") _items.SetLocalState(item.ItemId, "LOCAL_MODIFIED");
    }

    public long StagedSize(long itemId) { lock (_gate) { var l = GetLocal(itemId); return l is null ? -1 : new FileInfo(l.Path).Length; } }

    public void Flush(long itemId) { lock (_gate) if (_streams.TryGetValue(itemId, out var s)) s.Flush(true); }

    public void SetModifiedTime(ItemRow item, long fileTime)
    {
        lock (_gate)
        {
            _items.SetModifiedTime(item.ItemId, fileTime);
            if (item.DriveId is not null && item.LocalState == "SYNCED")
                _ops.Enqueue(item.AccountId, OpKind.Rename, item.ItemId, new JsonObject { ["modifiedTime"] = DateTimeOffset.FromFileTime(fileTime).UtcDateTime.ToString("o") }, notBefore: _clock().AddSeconds(5));
        }
    }

    // ---------- delete ----------

    public void Delete(ItemRow item)
    {
        lock (_gate)
        {
            Trace?.Invoke($"delete item {item.ItemId} '{item.WinName}' drive={item.DriveId is not null}");
            _tracker.Forget(item.ItemId);
            if (item.DriveId is null)
            {
                // never reached Drive: cancel anything queued for it and remove it
                _ops.CancelLiveFor(item.ItemId, OpKind.CreateFolder, OpKind.UploadNew, OpKind.UploadUpdate, OpKind.Rename, OpKind.Move);
                DropStaging(item.ItemId); _items.DeleteRow(item.ItemId);
                return;
            }
            DropStaging(item.ItemId);
            _items.HideDeleted(item.ItemId);
            _ops.CancelLiveFor(item.ItemId, OpKind.UploadUpdate, OpKind.Rename, OpKind.Move);
            var payload = new JsonObject { ["driveId"] = item.DriveId };
            if (item.IsFolder)
            {
                // Drive trashes everything inside a trashed folder: first let pending moves of items out of it reach Drive
                var movesOut = _ops.Live(item.AccountId).Where(o => o.Kind == OpKind.Move && o.ItemId != item.ItemId && MovesOutOf(o, item.ItemId)).Select(o => (JsonNode)o.OpId).ToArray();
                if (movesOut.Length > 0) payload["waitFor"] = new JsonArray(movesOut);
                _ops.Enqueue(item.AccountId, OpKind.Trash, item.ItemId, payload); return;
            }
            long? depends = null; var hold = _o.HoldWindow;
            if (WasFullyReadRecently?.Invoke(item) == true && FindMoveGuardTarget(item) is { } copyId)
            {
                payload["moveGuard"] = true; payload["guardItemId"] = copyId;
                hold = hold > MoveGuardWindow ? hold : MoveGuardWindow;                   // wait for the copy's upload to appear and finish
                if (_ops.LatestUpload(copyId) is { } up && up.State != OpState.Done) depends = up.OpId;
            }
            var op = _ops.Enqueue(item.AccountId, OpKind.Trash, item.ItemId, payload, dependsOn: depends, notBefore: _clock() + hold);
            if (_det.Hold(item.ItemId, item.DriveId, item.ParentItemId ?? 0, NameMapper.Key(item.WinName), out _)) _heldOp[item.ItemId] = op;
        }
    }

    private static bool MovesOutOf(OperationRow move, long folderItemId) =>
        JsonNode.Parse(move.Payload)?["oldParentItemId"]?.GetValue<long>() == folderItemId;

    // ---------- rename / move ----------

    public void Rename(ItemRow item, ItemRow newParent, string newWinName, bool replaceIfExists)
    {
        lock (_gate)
        {
            if (item.AccountId != newParent.AccountId) throw new WriteException(FileSystemBase.STATUS_NOT_SAME_DEVICE, "different account");
            var existing = _items.Lookup(newParent.ItemId, newWinName);
            Trace?.Invoke($"rename item {item.ItemId} '{item.WinName}'(drive={item.DriveId is not null}) -> '{newWinName}' parent {item.ParentItemId}->{newParent.ItemId} replace={replaceIfExists} existing={existing?.ItemId}(drive={existing?.DriveId is not null})");
            var identityTransferred = false;
            if (existing is not null && existing.ItemId != item.ItemId)
            {
                if (!replaceIfExists) throw new WriteException(FileSystemBase.STATUS_OBJECT_NAME_COLLISION, "exists");
                if (existing.IsFolder || item.IsFolder) throw new WriteException(FileSystemBase.STATUS_ACCESS_DENIED, "cannot replace a folder");
                identityTransferred = DirectReplace(existing, item);
                item = Row(item.ItemId);
            }

            var oldParent = item.ParentItemId ?? 0;
            var oldKey = NameMapper.Key(item.WinName);
            var parentChanged = oldParent != newParent.ItemId;
            var nameChanged = !string.Equals(item.WinName, newWinName, StringComparison.Ordinal);
            _items.Relocate(item.ItemId, newParent.ItemId, newWinName);

            if (IsTempName(item.WinName) && !IsTempName(newWinName)) _tracker.Forget(item.ItemId);
            else if (!IsTempName(item.WinName) && IsTempName(newWinName) && item.DriveId is null) _tracker.Track(item.ItemId, _handles.ContainsKey(item.ItemId));

            if (item.DriveId is not null && !identityTransferred && (parentChanged || nameChanged))
            {
                var payload = new JsonObject { ["oldParentItemId"] = oldParent };
                var kind = parentChanged ? OpKind.Move : OpKind.Rename;
                var op = _ops.Enqueue(item.AccountId, kind, item.ItemId, payload, notBefore: _clock() + _o.HoldWindow);
                if (!item.IsFolder && _det.Hold(item.ItemId, item.DriveId, oldParent, oldKey, out _)) _heldOp[item.ItemId] = op;
            }

            if (!item.IsFolder && _det.OnNameTaken(item.ItemId, newParent.ItemId, NameMapper.Key(newWinName)) is { } t) ApplyTransfer(t, item.ItemId);
        }
    }

    /// <returns>true when the target's Drive identity moved onto the source (no remote rename is then needed: Drive already has the name)</returns>
    private bool DirectReplace(ItemRow target, ItemRow source)
    {
        if (target.DriveId is not null)
        {
            if (source.DriveId is not null) _ops.Enqueue(source.AccountId, OpKind.Trash, source.ItemId, new JsonObject { ["driveId"] = source.DriveId });
            var rev = target.HeadRevisionId;
            // a rename or move of the replaced file that has not reached Drive yet must still happen for the file that takes over its identity
            var pendingMeta = _ops.Live(target.AccountId).Where(o => o.ItemId == target.ItemId && o.Kind is OpKind.Rename or OpKind.Move).OrderBy(o => o.OpId).FirstOrDefault();
            Trace?.Invoke($"replace: target {target.ItemId} -> source {source.ItemId}; pending metadata op={pendingMeta?.OpId} state={pendingMeta?.State}");
            var oldParent = pendingMeta is null ? null : JsonNode.Parse(pendingMeta.Payload)?["oldParentItemId"]?.GetValue<long>();
            _ops.CancelLiveFor(target.ItemId, OpKind.UploadNew, OpKind.UploadUpdate, OpKind.Rename, OpKind.Move, OpKind.Trash);
            _items.TransferIdentity(target.ItemId, source.ItemId);
            DropStaging(target.ItemId); _tracker.Forget(target.ItemId); _items.DeleteRow(target.ItemId);
            if (pendingMeta is not null)
                _ops.Enqueue(source.AccountId, OpKind.Move, source.ItemId, new JsonObject { ["oldParentItemId"] = oldParent ?? source.ParentItemId ?? 0 }, notBefore: _clock() + _o.HoldWindow);
            var l = EnsureLocal(source.ItemId, rev, dirty: true);
            Sql("UPDATE local_files SET base_revision_id=@r,dirty=1,last_write=@t WHERE item_id=@i", ("@r", rev), ("@t", NowS), ("@i", source.ItemId));
            return true;
        }
        _ops.CancelLiveFor(target.ItemId, OpKind.UploadNew, OpKind.UploadUpdate, OpKind.CreateFolder);
        DropStaging(target.ItemId); _tracker.Forget(target.ItemId); _items.DeleteRow(target.ItemId);
        return false;
    }

    /// <summary>Spec 14.2 transfer: <paramref name="t"/>.FromItemId's Drive identity moves to <paramref name="toItemId"/>.</summary>
    private void ApplyTransfer(Transfer t, long toItemId)
    {
        var from = _items.GetById(t.FromItemId);
        if (from is null) return;
        var toBefore = Row(toItemId);
        if (toBefore.DriveId is not null && toBefore.DriveId != t.DriveId)
            _ops.Enqueue(toBefore.AccountId, OpKind.Trash, toItemId, new JsonObject { ["driveId"] = toBefore.DriveId });

        if (_heldOp.Remove(t.FromItemId, out var held)) _ops.SetState(held, OpState.Cancelled, "safe-save transfer");
        _ops.CancelLiveFor(t.FromItemId, OpKind.Rename, OpKind.Move, OpKind.Trash, OpKind.UploadUpdate);

        _items.TransferIdentity(t.FromItemId, toItemId);
        EnsureLocal(toItemId, from.HeadRevisionId, dirty: true);
        Sql("UPDATE local_files SET base_revision_id=@r,dirty=1,last_write=@t WHERE item_id=@i", ("@r", from.HeadRevisionId), ("@t", NowS), ("@i", toItemId));

        if (from.LocalState == "LOCAL_DELETED") { DropStaging(from.ItemId); _items.DeleteRow(from.ItemId); }
        else _tracker.Track(from.ItemId, _handles.ContainsKey(from.ItemId));          // renamed-away original: real file if it survives 60 s
    }

    // ---------- background tick ----------

    /// <summary>Call about once per second: starts uploads whose debounce passed, releases orphans, prunes tombstones.</summary>
    public void Tick()
    {
        lock (_gate)
        {
            CleanFinishedStaging();
            _det.TakeExpired();
            foreach (var id in _tracker.TakeDue())
            {
                var row = _items.GetById(id);
                if (row is null || row.DriveId is not null) continue;
                try { Materialise(row, empty: row.Size == 0); } catch (WriteException) { continue; }
                Sql("UPDATE local_files SET dirty=1 WHERE item_id=@i", ("@i", id));
            }

            var cutoff = NowS - (long)_o.Debounce.TotalSeconds;
            var due = new List<long>();
            using (var cmd = _c.CreateCommand())
            {
                cmd.CommandText = "SELECT item_id FROM local_files WHERE dirty=1 AND open_handles=0 AND last_write<=@c";
                cmd.Parameters.AddWithValue("@c", cutoff);
                using var r = cmd.ExecuteReader(); while (r.Read()) due.Add(r.GetInt64(0));
            }
            foreach (var id in due)
            {
                var row = _items.GetById(id);
                if (row is null || row.Trashed) continue;
                if (_tracker.IsTracked(id)) continue;                                  // temp file still inside its 60 s window
                if (_ops.HasLiveUpload(id, includeRunning: true)) continue;      // a running upload re-queues itself via dirty=1 when it finishes
                var l = GetLocal(id)!;
                var size = new FileInfo(l.Path).Length;
                if (row.DriveId is null)
                {
                    var parent = row.ParentItemId!.Value;
                    var up = _ops.Enqueue(row.AccountId, OpKind.UploadNew, id, new JsonObject { ["itemId"] = id, ["size"] = size }, dependsOn: _ops.LiveCreateOpFor(row.AccountId, parent));
                    if (up > 0) _ops.LinkGuards(id, up);                              // a move-guarded delete in another account now waits for this upload
                }
                else
                    _ops.Enqueue(row.AccountId, OpKind.UploadUpdate, id, new JsonObject { ["itemId"] = id, ["size"] = size, ["baseRevisionId"] = l.BaseRev });
            }
        }
    }

    /// <summary>Staging copies whose upload finished are removed once idle (until the cache adopts them).</summary>
    private void CleanFinishedStaging()
    {
        var old = NowS - 60;
        var ids = new List<long>();
        using (var cmd = _c.CreateCommand())
        {
            cmd.CommandText = "SELECT l.item_id FROM local_files l CROSS JOIN items i ON i.item_id=l.item_id WHERE l.dirty=0 AND l.open_handles=0 AND l.last_write<=@o AND i.drive_id IS NOT NULL " +
                              "AND NOT EXISTS (SELECT 1 FROM operations o WHERE o.item_id=l.item_id AND o.state IN ('PENDING','RUNNING','WAIT_RETRY','WAIT_BUDGET','BLOCKED'))";
            cmd.Parameters.AddWithValue("@o", old);
            using var r = cmd.ExecuteReader(); while (r.Read()) ids.Add(r.GetInt64(0));
        }
        foreach (var id in ids)
        {
            var row = _items.GetById(id); var l = GetLocal(id);
            // the cache may take over the finished file instead of it being deleted and downloaded again (spec 14.4)
            if (row is not null && l is not null && !row.Trashed && Adopt is not null && File.Exists(l.Path) && Adopt(row, l.Path))
            {
                if (_streams.Remove(id, out var st)) st.Dispose();
                Sql("DELETE FROM local_files WHERE item_id=@i", ("@i", id));
            }
            else DropStaging(id);
        }
    }

    /// <summary>"Keep mine" (spec 16.3): the original takes the conflict copy's content and uploads it; the copy is then trashed.</summary>
    public void ReplaceContent(ItemRow target, ItemRow source)
    {
        lock (_gate)
        {
            if (_handles.GetValueOrDefault(target.ItemId) > 0) throw new WriteException(FileSystemBase.STATUS_SHARING_VIOLATION, "close the file first");
            var l = EnsureLocal(target.ItemId, target.HeadRevisionId, dirty: true);
            if (_streams.Remove(target.ItemId, out var old)) old.Dispose();
            using (var fs = new FileStream(l.Path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                var buf = new byte[1024 * 1024]; long off = 0;
                while (off < source.Size)
                {
                    var n = _data.Read(source, off, buf.AsSpan(0, (int)Math.Min(buf.Length, source.Size - off)));
                    if (n <= 0) throw new WriteException(FileSystemBase.STATUS_IO_DEVICE_ERROR, "could not read the conflict copy");
                    fs.Write(buf, 0, n); off += n;
                }
            }
            _items.SetSizeAndTime(target.ItemId, source.Size, FileTimeNow());
            Sql("UPDATE local_files SET dirty=1,last_write=@t WHERE item_id=@i", ("@t", NowS - (long)_o.Debounce.TotalSeconds - 1), ("@i", target.ItemId));
            if (source.DriveId is not null) _ops.Enqueue(source.AccountId, OpKind.Trash, source.ItemId, new JsonObject { ["driveId"] = source.DriveId }, dependsOn: null);
        }
    }

    /// <summary>True when this file was fully read from the cache a moment ago (the move guard only protects files that were just copied out).</summary>
    public Func<ItemRow, bool>? WasFullyReadRecently { get; set; }
    public TimeSpan MoveGuardWindow { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>Spec 16.2: a same-name, same-size file created in ANOTHER account within the window is the copy half of an Explorer move.</summary>
    private long? FindMoveGuardTarget(ItemRow deleted)
    {
        var min = (DateTimeOffset.UtcNow - MoveGuardWindow).ToFileTime();
        using var cmd = _c.CreateCommand();
        cmd.CommandText = "SELECT item_id FROM items WHERE account_id<>@a AND win_name_key=@k AND size=@s AND is_folder=0 AND trashed=0 AND created_time>=@m AND (drive_id IS NULL OR local_state<>'SYNCED' OR EXISTS(SELECT 1 FROM operations o WHERE o.item_id=items.item_id AND o.kind='UPLOAD_NEW')) ORDER BY item_id DESC LIMIT 1";
        cmd.Parameters.AddWithValue("@a", deleted.AccountId); cmd.Parameters.AddWithValue("@k", NameMapper.Key(deleted.WinName));
        cmd.Parameters.AddWithValue("@s", deleted.Size); cmd.Parameters.AddWithValue("@m", min);
        return cmd.ExecuteScalar() is long id ? id : null;
    }

    /// <summary>Offered each finished staging copy; return true after moving it away (into the cache).</summary>
    public Func<ItemRow, string, bool>? Adopt { get; set; }

    public void Dispose() { lock (_gate) { foreach (var s in _streams.Values) s.Dispose(); _streams.Clear(); } }
}
