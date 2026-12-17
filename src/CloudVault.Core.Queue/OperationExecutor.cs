using CloudVault.Core.Domain.Cache;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using CloudVault.Core.Data;
using CloudVault.Core.Domain.Google;
using CloudVault.Core.Domain.Queue;
using CloudVault.Core.Google;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core.Queue;

public sealed record ExecutorOptions(long ChunkBytes = 64L * 1024 * 1024, long DailyBudgetBytes = 740L * UploadBudget.Gb, int MaxBackoffSeconds = 64, BandwidthLimiter? UploadLimiter = null, string? StagingDir = null);

public enum ConflictKind { None, RemoteChanged }

/// <summary>Runs one operation against Drive (spec 14.4, 15). Owns no threads; the worker calls it.</summary>
public sealed class OperationExecutor
{
    private readonly SqliteConnection _c;
    private readonly string _account;
    private readonly IDriveGateway _gw;
    private readonly ExecutorOptions _o;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ItemRepository _items;
    private readonly OperationRepository _ops;
    public Action<string>? Log { get; set; }
    /// <summary>Raised after a conflict copy decision so the GUI can notify. (itemId, reason)</summary>
    public Action<long, string>? ConflictDetected { get; set; }
    /// <summary>Raised when something the user should know about happened (level, title, body) — e.g. a move that was stopped to keep the original.</summary>
    public Action<string, string, string>? Warn { get; set; }

    public OperationExecutor(SqliteConnection c, string accountId, IDriveGateway gw, ExecutorOptions? o = null, Func<DateTimeOffset>? clock = null)
    {
        _c = c; _account = accountId; _gw = gw; _o = o ?? new(); _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _items = new ItemRepository(c, accountId); _ops = new OperationRepository(c);
    }

    /// <summary>Executes and records the outcome in the queue. Never throws except for cancellation.</summary>
    public async Task RunAsync(OperationRow op, CancellationToken ct)
    {
        var started = _clock();
        try
        {
            await ExecuteAsync(op, ct).ConfigureAwait(false);
            _ops.SetState(op.OpId, OpState.Done);
            Log?.Invoke($"op {op.OpId} {op.Kind} RUNNING -> DONE");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _ops.SetState(op.OpId, OpState.Pending);                       // pause/shutdown: keeps session URI and offset
            throw;
        }
        catch (MoveAbortedException m)
        {
            _ops.SetState(op.OpId, OpState.Cancelled, m.Message);
            if (JsonNode.Parse(op.Payload)?["moveGuard"] is not null || op.Kind == OpKind.Trash) _items.Unhide(op.ItemId);
            Warn?.Invoke("warning", "Move did not finish", m.Message);
        }
        catch (BudgetWaitException w) { _ops.SetState(op.OpId, OpState.WaitBudget, "daily upload budget", w.Until); }
        catch (DependencyWaitException) { _ops.SetState(op.OpId, OpState.WaitRetry, "waiting for parent", _clock().AddSeconds(2)); }
        catch (Exception e) when (e is DriveException { Status: 401 } or global::Google.Apis.Auth.OAuth2.Responses.TokenResponseException)
        {
            // Sign-in was rejected: never fail the op. It waits (attempts not counted) until the user signs in again.
            _ops.SetState(op.OpId, OpState.WaitRetry, "waiting for you to sign in again", _clock().AddSeconds(60));
            Log?.Invoke($"op {op.OpId} {op.Kind} waiting for sign-in");
        }
        catch (DriveException e)
        {
            switch (e.Action)
            {
                case RetryAction.BlockAccountFull: _ops.SetState(op.OpId, OpState.Blocked, "account is full"); break;
                case RetryAction.WaitBudget: _ops.SetState(op.OpId, OpState.WaitBudget, "upload limit", _clock().AddHours(1), true); break;
                case RetryAction.Backoff or RetryAction.RefreshTokenThenRetryOnce:
                    _ops.SetState(op.OpId, OpState.WaitRetry, e.Message, _clock() + RetryPolicy.Backoff(Math.Min(op.Attempts + 1, 10), 0.5, _o.MaxBackoffSeconds), true); break;
                case RetryAction.NoRetryPollChanges: _ops.SetState(op.OpId, OpState.Failed, "not found on Drive (will resync)"); break;
                default: _ops.SetState(op.OpId, OpState.Failed, $"{e.Status} {e.Reason}: {e.Message}"); break;
            }
            Log?.Invoke($"op {op.OpId} {op.Kind} failed {e.Status} {e.Reason} -> {e.Action}");
        }
        catch (HttpRequestException e) { _ops.SetState(op.OpId, OpState.WaitRetry, "network: " + e.Message, _clock() + RetryPolicy.Backoff(Math.Min(op.Attempts + 1, 10), 0.5, _o.MaxBackoffSeconds), true); }
        catch (IOException e) { _ops.SetState(op.OpId, OpState.WaitRetry, "io: " + e.Message, _clock().AddSeconds(30), true); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // An unexpected bug must never kill the worker or strand the op in RUNNING: retry a few times, then fail visibly.
            Log?.Invoke($"op {op.OpId} {op.Kind} unexpected {e.GetType().Name}: {e.Message}\n{e.StackTrace}");
            if (op.Attempts >= 4) _ops.SetState(op.OpId, OpState.Failed, $"unexpected error: {e.GetType().Name}: {e.Message}");
            else _ops.SetState(op.OpId, OpState.WaitRetry, $"unexpected error: {e.GetType().Name}: {e.Message}", _clock() + RetryPolicy.Backoff(op.Attempts + 1, 0.5, _o.MaxBackoffSeconds), true);
        }
    }

    private sealed class BudgetWaitException(DateTimeOffset until) : Exception { public DateTimeOffset Until { get; } = until; }
    private sealed class DependencyWaitException : Exception;
    private sealed class MoveAbortedException(string message) : Exception(message);

    private async Task ExecuteAsync(OperationRow op, CancellationToken ct)
    {
        switch (op.Kind)
        {
            case OpKind.CreateFolder: await CreateFolderAsync(op, ct).ConfigureAwait(false); break;
            case OpKind.UploadNew: case OpKind.UploadUpdate: await UploadAsync(op, ct).ConfigureAwait(false); break;
            case OpKind.Rename: case OpKind.Move: await PatchAsync(op, ct).ConfigureAwait(false); break;
            case OpKind.Trash: await TrashAsync(op, true, ct).ConfigureAwait(false); break;
            case OpKind.Untrash: await TrashAsync(op, false, ct).ConfigureAwait(false); break;
            case OpKind.XAccountCopy: await XAccountCopyAsync(op, ct).ConfigureAwait(false); break;
            default: throw new NotSupportedException(op.Kind.ToString());
        }
    }

    private string ParentDriveId(long parentItemId)
    {
        var p = _items.GetById(parentItemId) ?? throw new DriveException(RetryAction.NoRetryFail, 400, null, "parent vanished");
        return p.DriveId ?? throw new DependencyWaitException();
    }

    // ---------- folders and metadata ----------

    private async Task CreateFolderAsync(OperationRow op, CancellationToken ct)
    {
        var item = _items.GetById(op.ItemId); if (item is null) return;
        if (item.DriveId is not null) return;                                    // already adopted
        var parent = ParentDriveId(item.ParentItemId!.Value);
        DriveFile? f = op.Attempts > 0 ? (await _gw.FindByAppPropertyAsync("cvop", op.IdempotencyKey, ct).ConfigureAwait(false)).FirstOrDefault() : null;
        f ??= await _gw.CreateFolderAsync(parent, item.DriveName, op.IdempotencyKey, ct).ConfigureAwait(false);
        if (!await KeepOrDiscardCreatedAsync(item, f, ct).ConfigureAwait(false)) return;
        _items.SetDriveIdentity(item.ItemId, f.Id, null, f.HeadRevisionId, f.Version, 0);
        _items.SetLocalState(item.ItemId, "SYNCED");
        EnqueueDrift(item);
    }

    /// <summary>
    /// The user may delete a file or folder while it is being created on Drive. The new Drive item must then go to the Trash at once,
    /// otherwise the change feed would bring it back as a "new" file (found by scripts/soak.py).
    /// </summary>
    private async Task<bool> KeepOrDiscardCreatedAsync(ItemRow startedAs, DriveFile created, CancellationToken ct)
    {
        if (_items.GetById(startedAs.ItemId) is not null) return true;
        await _gw.UpdateMetadataAsync(created.Id, new MetadataPatch(Trashed: true), ct).ConfigureAwait(false);
        Log?.Invoke($"op: '{startedAs.WinName}' was deleted while it was being created; the new Drive copy was moved to the Trash");
        return false;
    }

    /// <summary>The user may rename or move a never-synced item while it is being created: bring Drive in line with the current name and place.</summary>
    private void EnqueueDrift(ItemRow startedAs)
    {
        var now = _items.GetById(startedAs.ItemId);
        if (now is null || now.DriveId is null) return;
        var moved = now.ParentItemId != startedAs.ParentItemId;
        if (!moved && now.DriveName == startedAs.DriveName) return;
        _ops.Enqueue(_account, moved ? OpKind.Move : OpKind.Rename, now.ItemId, new JsonObject { ["oldParentItemId"] = startedAs.ParentItemId ?? 0 });
    }

    private async Task PatchAsync(OperationRow op, CancellationToken ct)
    {
        var item = _items.GetById(op.ItemId); if (item?.DriveId is null) return;
        var p = JsonNode.Parse(op.Payload)!.AsObject();
        string? add = null, remove = null;
        if (op.Kind == OpKind.Move && p["oldParentItemId"] is { } old)
        {
            var oldDrive = _items.GetById(old.GetValue<long>())?.DriveId;
            var newDrive = ParentDriveId(item.ParentItemId!.Value);
            if (oldDrive != newDrive) { add = newDrive; remove = oldDrive; }
        }
        DateTimeOffset? mt = p["modifiedTime"] is { } m ? DateTimeOffset.Parse(m.GetValue<string>()) : null;
        var f = await _gw.UpdateMetadataAsync(item.DriveId, new MetadataPatch(Name: item.DriveName, AddParent: add, RemoveParent: remove, ModifiedTime: mt), ct).ConfigureAwait(false);
        var fresh = _items.GetById(item.ItemId) ?? item;                      // the file may have been written to while the patch was in flight
        _items.SetDriveIdentity(item.ItemId, f.Id, f.Md5 ?? item.Md5, f.HeadRevisionId ?? item.HeadRevisionId, f.Version, fresh.Size);
        if (fresh.LocalState != "SYNCED") _items.SetLocalState(item.ItemId, fresh.LocalState);
    }

    private async Task TrashAsync(OperationRow op, bool trash, CancellationToken ct)
    {
        var payload = JsonNode.Parse(op.Payload)!;
        var driveId = payload["driveId"]!.GetValue<string>();
        if (trash && payload["after"] is JsonArray after) WaitForMovedCopies(after.Select(n => n!.GetValue<long>()).ToList());
        if (trash && payload["waitFor"] is JsonArray waitFor)                     // moves out of this folder must reach Drive first, or Drive trashes the files with it
            foreach (var id in waitFor)
                if (_ops.Get(id!.GetValue<long>()) is { State: OpState.Pending or OpState.Running or OpState.WaitRetry or OpState.WaitBudget or OpState.Blocked }) throw new DependencyWaitException();
        await _gw.UpdateMetadataAsync(driveId, new MetadataPatch(Trashed: trash), ct).ConfigureAwait(false);   // never files.delete
    }

    /// <summary>
    /// A moved folder is trashed only after every file copy was handed over AND uploaded (spec 16.2). Trashing the folder first would
    /// trash the files before their copies exist.
    /// </summary>
    private void WaitForMovedCopies(IReadOnlyList<long> copyOpIds)
    {
        foreach (var id in copyOpIds)
        {
            var copy = _ops.Get(id);
            if (copy is null || copy.State is OpState.Failed or OpState.Cancelled) throw new MoveAbortedException("A file could not be copied to the other account, so the original folder was kept.");
            if (copy.State != OpState.Done) throw new DependencyWaitException();
            if (JsonNode.Parse(copy.Payload)?["uploadOpId"] is { } up)
            {
                var u = _ops.Get(up.GetValue<long>());
                if (u is null || u.State is OpState.Failed or OpState.Cancelled) throw new MoveAbortedException("A file could not be uploaded to the other account, so the original folder was kept.");
                if (u.State != OpState.Done) throw new DependencyWaitException();
            }
        }
    }

    // ---------- cross-account copy (spec 16.2 "Move to account") ----------

    /// <summary>Downloads one file from this account, verifies its MD5, and hands it to the target account's upload queue.</summary>
    private async Task XAccountCopyAsync(OperationRow op, CancellationToken ct)
    {
        var payload = JsonNode.Parse(op.Payload)!.AsObject();
        if (payload["uploadOpId"] is not null) return;                            // handed over before a restart: nothing left to do
        var src = _items.GetById(op.ItemId);
        if (src is null || src.Trashed || src.DriveId is null) return;
        var dstParent = _items.GetById(payload["dstParentItemId"]!.GetValue<long>()) ?? throw new MoveAbortedException("The destination folder no longer exists.");
        var deleteSource = payload["deleteSource"]?.GetValue<bool>() ?? false;
        var staging = _o.StagingDir ?? throw new InvalidOperationException("no staging folder configured");
        Directory.CreateDirectory(staging);
        var tmp = Path.Combine(staging, Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            long total = 0;
            if (src.Size > 0)
            {
                await using var s = await _gw.OpenRangeAsync(src.DriveId, 0, null, ct).ConfigureAwait(false);
                await using var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None);
                var buf = new byte[1024 * 1024]; int n;
                while ((n = await s.ReadAsync(buf, ct).ConfigureAwait(false)) > 0) { f.Write(buf, 0, n); md5.AppendData(buf, 0, n); total += n; }
            }
            else File.Create(tmp).Dispose();
            var hash = Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
            if (total != src.Size || (!string.IsNullOrEmpty(src.Md5) && !string.Equals(hash, src.Md5, StringComparison.OrdinalIgnoreCase)))
                throw new DriveException(RetryAction.NoRetryFail, 0, "checksum", $"The download of '{src.WinName}' did not match Google's checksum.");

            using var tx = _c.BeginTransaction();
            var dst = new ItemRepository(_c, dstParent.AccountId);
            var name = UniqueName(dst, dstParent.ItemId, src.WinName);
            var id = dst.InsertLocal(dstParent.AccountId, dstParent.ItemId, name, false, src.MimeType ?? "application/octet-stream");
            dst.SetSizeAndTime(id, total, src.ModifiedTime ?? _clock().ToFileTime());
            using (var cmd = _c.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO local_files(item_id,path,base_revision_id,dirty,open_handles,last_write) VALUES(@i,@p,NULL,1,0,@t)";
                cmd.Parameters.AddWithValue("@i", id); cmd.Parameters.AddWithValue("@p", tmp); cmd.Parameters.AddWithValue("@t", _clock().ToUnixTimeSeconds() - 3600);
                cmd.ExecuteNonQuery();
            }
            var upload = _ops.Enqueue(dstParent.AccountId, OpKind.UploadNew, id, new JsonObject { ["itemId"] = id, ["size"] = total }, dependsOn: _ops.LiveCreateOpFor(dstParent.AccountId, dstParent.ItemId));
            payload["uploadOpId"] = upload; _ops.UpdatePayload(op.OpId, payload);
            if (deleteSource)
                _ops.Enqueue(_account, OpKind.Trash, src.ItemId, new JsonObject { ["driveId"] = src.DriveId, ["moveGuard"] = true }, dependsOn: upload);
            tx.Commit();
            tmp = "";                                                             // ownership passed to the upload queue
        }
        finally { if (tmp != "") try { File.Delete(tmp); } catch (IOException) { } }
    }

    private static string UniqueName(ItemRepository repo, long parentId, string wanted)
    {
        if (repo.Lookup(parentId, wanted) is null) return wanted;
        var ext = Path.GetExtension(wanted); var stem = wanted[..^ext.Length];
        for (var i = 2; ; i++) { var n = $"{stem} ({i}){ext}"; if (repo.Lookup(parentId, n) is null) return n; }
    }

    // ---------- uploads ----------

    private async Task UploadAsync(OperationRow op, CancellationToken ct)
    {
        var item = _items.GetById(op.ItemId); if (item is null) return;
        var l = LocalFile(item.ItemId);
        if (l is null) return;                                                   // nothing staged (deleted meanwhile)
        var size = new FileInfo(l.Path).Length;
        var snapshotWrite = l.LastWrite;

        // budget (spec 18.2)
        var ledger = Ledger();
        if (UploadBudget.NextStart(ledger, size, _clock(), _o.DailyBudgetBytes) is { } wait) throw new BudgetWaitException(wait);

        var isUpdate = item.DriveId is not null;                       // identity decides, not the op kind: never create a second Drive file
        string? parentDrive = null;
        if (!isUpdate) { parentDrive = ParentDriveId(item.ParentItemId!.Value); }
        else
        {
            var cur = await _gw.GetFileAsync(item.DriveId!, ct).ConfigureAwait(false);
            if (cur.Trashed || (l.BaseRev is not null && cur.HeadRevisionId != l.BaseRev))
            { await ResolveConflictAsync(item, l, cur, ct).ConfigureAwait(false); return; }
        }

        var target = new UploadTarget(isUpdate ? item.DriveId : null, parentDrive, item.DriveName, item.MimeType ?? "application/octet-stream",
            item.ModifiedTime is { } mt ? DateTimeOffset.FromFileTime(mt) : null, op.IdempotencyKey);

        DriveFile? done = null;
        for (var attempt = 0; attempt < 2 && done is null; attempt++)
        {
            var (file, md5) = await SendAsync(op, target, l.Path, size, attempt > 0, ct).ConfigureAwait(false);
            if (file.Md5 is not null && !string.Equals(file.Md5, md5, StringComparison.OrdinalIgnoreCase))
            {
                _ops.SetUploadSession(op.OpId, null, 0, size);
                if (attempt == 1) throw new DriveException(RetryAction.NoRetryFail, 0, "md5Mismatch", "Uploaded file failed its checksum twice");
                op = _ops.Get(op.OpId)!;
                continue;
            }
            done = file;
        }

        // deleted while uploading: the bytes were sent (count them), but the Drive copy must not come back
        if (!isUpdate && !await KeepOrDiscardCreatedAsync(item, done!, ct).ConfigureAwait(false))
        {
            using var lc = _c.CreateCommand();
            lc.CommandText = "INSERT INTO upload_ledger(account_id,ts,bytes) VALUES(@a,@t,@b)";
            lc.Parameters.AddWithValue("@a", _account); lc.Parameters.AddWithValue("@t", _clock().ToUnixTimeSeconds()); lc.Parameters.AddWithValue("@b", size);
            lc.ExecuteNonQuery();
            return;
        }

        // success: one transaction
        using var tx = _c.BeginTransaction();
        var after = LocalFile(item.ItemId);
        var unchanged = after is not null && after.LastWrite == snapshotWrite && new FileInfo(after.Path).Length == size;
        // if the user wrote to the file while it uploaded, the item keeps its newer size: only Drive's identity and revision are updated
        var keepSize = unchanged ? size : (_items.GetById(item.ItemId)?.Size ?? size);
        _items.SetDriveIdentity(item.ItemId, done!.Id, done.Md5, done.HeadRevisionId, done.Version, keepSize);
        using (var cmd = _c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE local_files SET dirty=@d,base_revision_id=@r WHERE item_id=@i";
            cmd.Parameters.AddWithValue("@d", unchanged ? 0 : 1); cmd.Parameters.AddWithValue("@r", done.HeadRevisionId); cmd.Parameters.AddWithValue("@i", item.ItemId);
            cmd.ExecuteNonQuery();
        }
        if (!unchanged) _items.SetLocalState(item.ItemId, "LOCAL_MODIFIED");
        using (var cmd = _c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO upload_ledger(account_id,ts,bytes) VALUES(@a,@t,@b)";
            cmd.Parameters.AddWithValue("@a", _account); cmd.Parameters.AddWithValue("@t", _clock().ToUnixTimeSeconds()); cmd.Parameters.AddWithValue("@b", size);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        if (!isUpdate) EnqueueDrift(item);
    }

    private async Task<(DriveFile File, string Md5)> SendAsync(OperationRow op, UploadTarget target, string path, long size, bool restart, CancellationToken ct)
    {
        // a session declared for a different size belongs to older content (the file was rewritten meanwhile): never resume it
        Uri? session = !restart && op.UploadSessionUri is { } u && (op.BytesTotal is null || op.BytesTotal == size) ? new Uri(u) : null;
        long offset = 0;

        if (session is not null)
        {
            var q = await _gw.QueryUploadOffsetAsync(session, size, ct).ConfigureAwait(false);
            if (q is null) session = null;                                       // expired: start again from 0
            else if (q == size && size > 0) { return await AdoptCompletedAsync(op, target, path, size, ct).ConfigureAwait(false); }
            else offset = q.Value;
        }
        if (session is null)
        {
            if (op.Attempts > 0 && target.FileId is null &&
                (await _gw.FindByAppPropertyAsync("cvop", op.IdempotencyKey, ct).ConfigureAwait(false)).FirstOrDefault() is { } existing)
                return (existing, Md5Of(path, size));                              // an earlier attempt finished unnoticed: adopt, never create twice
            session = await _gw.StartResumableUploadAsync(target, size, ct).ConfigureAwait(false);
            offset = 0;
            _ops.SetUploadSession(op.OpId, session.ToString(), 0, size);          // BEFORE any data is sent
        }
        else Log?.Invoke($"op {op.OpId} resumed upload at offset {offset}");

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        HashPrefix(md5, fs, offset);

        if (size == 0)
        {
            var empty = await _gw.UploadChunkAsync(session, new MemoryStream(), 0, 0, ct).ConfigureAwait(false);
            return (empty.File ?? throw new InvalidOperationException("no file in final response"), Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant());
        }

        while (offset < size)
        {
            ct.ThrowIfCancellationRequested();
            var chunk = _o.UploadLimiter is { } lim ? BandwidthLimiter.ChunkFor(lim.Limit, _o.ChunkBytes) : _o.ChunkBytes;
            var len = (int)Math.Min(chunk, size - offset);
            if (_o.UploadLimiter is { } limiter) await limiter.WaitAsync(len, ct).ConfigureAwait(false);
            var buf = new byte[len];
            fs.Position = offset;
            fs.ReadExactly(buf);
            md5.AppendData(buf);
            var prog = await _gw.UploadChunkAsync(session, new MemoryStream(buf), offset, size, ct).ConfigureAwait(false);
            offset += len;
            _ops.SetProgress(op.OpId, offset);
            if (prog.Complete) return (prog.File!, Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant());
            if (prog.NextOffset is { } n && n != offset) { offset = n; fs.Position = offset; md5.GetHashAndReset(); HashPrefix(md5, fs, offset); }
        }
        throw new DriveException(RetryAction.Backoff, 0, null, "upload ended without a final response");
    }

    private async Task<(DriveFile, string)> AdoptCompletedAsync(OperationRow op, UploadTarget target, string path, long size, CancellationToken ct)
    {
        DriveFile? f = target.FileId is not null
            ? await _gw.GetFileAsync(target.FileId, ct).ConfigureAwait(false)
            : (await _gw.FindByAppPropertyAsync("cvop", op.IdempotencyKey, ct).ConfigureAwait(false)).FirstOrDefault();
        return f is null ? throw new DriveException(RetryAction.Backoff, 0, null, "session complete but file not found yet") : (f, Md5Of(path, size));
    }

    private static void HashPrefix(IncrementalHash h, FileStream fs, long count)
    {
        var buf = new byte[1024 * 1024]; fs.Position = 0;
        for (long done = 0; done < count;) { var n = fs.Read(buf, 0, (int)Math.Min(buf.Length, count - done)); if (n == 0) break; h.AppendData(buf, 0, n); done += n; }
    }

    private static string Md5Of(string path, long size)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(MD5.HashData(fs)).ToLowerInvariant();
    }

    // ---------- conflicts (spec 16.3) ----------

    private async Task ResolveConflictAsync(ItemRow item, LocalRow l, DriveFile remote, CancellationToken ct)
    {
        var deleted = remote.Trashed;
        var reason = deleted ? "REMOTE_DELETED" : "REMOTE_CHANGED";
        long conflictItem;
        if (deleted)
        {
            // local content becomes a new file with the original name; the old identity is dropped
            using (var cmd = _c.CreateCommand()) { cmd.CommandText = "UPDATE items SET drive_id=NULL,local_state='LOCAL_NEW' WHERE item_id=@i"; cmd.Parameters.AddWithValue("@i", item.ItemId); cmd.ExecuteNonQuery(); }
            _ops.Enqueue(_account, OpKind.UploadNew, item.ItemId, new JsonObject { ["itemId"] = item.ItemId, ["size"] = new FileInfo(l.Path).Length });
            conflictItem = item.ItemId;
        }
        else
        {
            // keep both: this item becomes the conflict copy (new name, no identity); the original item re-syncs from Drive via the change poller
            var stamp = _clock().ToLocalTime().ToString("yyyy-MM-dd HHmm");
            var dot = item.WinName.LastIndexOf('.');
            var name = $"{(dot > 0 ? item.WinName[..dot] : item.WinName)} (conflict {Environment.MachineName} {stamp}){(dot > 0 ? item.WinName[dot..] : "")}";
            var copy = _items.InsertLocal(_account, item.ParentItemId!.Value, name, false, item.MimeType ?? "application/octet-stream");
            using (var cmd = _c.CreateCommand())
            {
                cmd.CommandText = "UPDATE local_files SET item_id=@n,base_revision_id=NULL WHERE item_id=@o"; cmd.Parameters.AddWithValue("@n", copy); cmd.Parameters.AddWithValue("@o", item.ItemId); cmd.ExecuteNonQuery();
            }
            _items.SetSizeAndTime(copy, new FileInfo(l.Path).Length, item.ModifiedTime ?? DateTimeOffset.UtcNow.ToFileTime());
            _items.SetDriveIdentity(item.ItemId, item.DriveId!, remote.Md5, remote.HeadRevisionId, remote.Version, remote.Size);   // original takes the remote version
            _items.SetLocalState(copy, "LOCAL_NEW");
            _ops.Enqueue(_account, OpKind.UploadNew, copy, new JsonObject { ["itemId"] = copy, ["size"] = new FileInfo(l.Path).Length });
            conflictItem = copy;
        }
        using (var cmd = _c.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO conflicts(item_id,conflict_item_id,reason,detected_at) VALUES(@i,@c,@r,@t)";
            cmd.Parameters.AddWithValue("@i", item.ItemId); cmd.Parameters.AddWithValue("@c", conflictItem); cmd.Parameters.AddWithValue("@r", reason); cmd.Parameters.AddWithValue("@t", _clock().ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
        ConflictDetected?.Invoke(item.ItemId, reason);
    }

    // ---------- small queries ----------

    private sealed record LocalRow(string Path, string? BaseRev, long LastWrite);

    private LocalRow? LocalFile(long itemId)
    {
        using var cmd = _c.CreateCommand(); cmd.CommandText = "SELECT path,base_revision_id,last_write FROM local_files WHERE item_id=@i"; cmd.Parameters.AddWithValue("@i", itemId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new LocalRow(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetInt64(2)) : null;
    }

    private List<LedgerEntry> Ledger()
    {
        var l = new List<LedgerEntry>();
        using var cmd = _c.CreateCommand(); cmd.CommandText = "SELECT ts,bytes FROM upload_ledger WHERE account_id=@a AND ts>@t"; cmd.Parameters.AddWithValue("@a", _account); cmd.Parameters.AddWithValue("@t", _clock().AddHours(-24).ToUnixTimeSeconds());
        using var r = cmd.ExecuteReader();
        while (r.Read()) l.Add(new LedgerEntry(DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(0)), r.GetInt64(1)));
        return l;
    }
}
