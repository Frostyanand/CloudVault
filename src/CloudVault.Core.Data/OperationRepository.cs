using System.Text.Json;
using System.Text.Json.Nodes;
using CloudVault.Core.Domain.Queue;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core.Data;

public sealed record OperationRow(
    long OpId, string AccountId, OpKind Kind, long ItemId, string Payload, long? DependsOn, OpState State, int Attempts,
    DateTimeOffset? NextAttempt, string IdempotencyKey, string? UploadSessionUri, long? UploadOffset, long? BytesTotal, long? BytesDone, string? LastError);

/// <summary>Durable operation queue (spec 15). Every remote-changing action is a row here before anything is sent.</summary>
public sealed class OperationRepository(SqliteConnection c)
{
    private static readonly Dictionary<OpKind, string> KindNames = new()
    {
        [OpKind.CreateFolder] = "CREATE_FOLDER", [OpKind.UploadNew] = "UPLOAD_NEW", [OpKind.UploadUpdate] = "UPLOAD_UPDATE",
        [OpKind.Rename] = "RENAME", [OpKind.Move] = "MOVE", [OpKind.Trash] = "TRASH", [OpKind.Untrash] = "UNTRASH", [OpKind.XAccountCopy] = "XACCOUNT_COPY",
    };
    private static readonly Dictionary<OpState, string> StateNames = new()
    {
        [OpState.Pending] = "PENDING", [OpState.Running] = "RUNNING", [OpState.WaitRetry] = "WAIT_RETRY", [OpState.WaitBudget] = "WAIT_BUDGET",
        [OpState.Blocked] = "BLOCKED", [OpState.Done] = "DONE", [OpState.Failed] = "FAILED", [OpState.Cancelled] = "CANCELLED",
    };
    private static OpKind KindOf(string s) => KindNames.First(k => k.Value == s).Key;
    private static OpState StateOf(string s) => StateNames.First(k => k.Value == s).Key;

    private SqliteCommand Cmd(string sql, params (string, object?)[] ps)
    {
        var cmd = c.CreateCommand(); cmd.CommandText = sql;
        foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        return cmd;
    }
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private const string Cols = "op_id,account_id,kind,item_id,payload,depends_on,state,attempts,next_attempt,idempotency_key,upload_session_uri,upload_offset,bytes_total,bytes_done,last_error";

    private static OperationRow Read(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), KindOf(r.GetString(2)), r.GetInt64(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetInt64(5), StateOf(r.GetString(6)),
        r.GetInt32(7), r.IsDBNull(8) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(8)), r.GetString(9), r.IsDBNull(10) ? null : r.GetString(10),
        r.IsDBNull(11) ? null : r.GetInt64(11), r.IsDBNull(12) ? null : r.GetInt64(12), r.IsDBNull(13) ? null : r.GetInt64(13), r.IsDBNull(14) ? null : r.GetString(14));

    public OperationRow? Get(long opId)
    {
        using var cmd = Cmd($"SELECT {Cols} FROM operations WHERE op_id=@i", ("@i", opId));
        using var r = cmd.ExecuteReader();
        return r.Read() ? Read(r) : null;
    }

    public List<OperationRow> Live(string accountId)
    {
        using var cmd = Cmd($"SELECT {Cols} FROM operations WHERE account_id=@a AND state IN ('PENDING','RUNNING','WAIT_RETRY','WAIT_BUDGET','BLOCKED') ORDER BY op_id", ("@a", accountId));
        var l = new List<OperationRow>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) l.Add(Read(r));
        return l;
    }

    /// <summary>
    /// The live ops the coalescing rules (spec 15.3) can look at: those for the same item, plus queued trashes (ancestor/descendant checks).
    /// Reading the whole queue for every new op made a copy of hundreds of thousands of files slower with every file.
    /// </summary>
    private List<OperationRow> LiveRelevantTo(string accountId, long itemId)
    {
        using var cmd = Cmd($"SELECT {Cols} FROM operations WHERE account_id=@a AND state IN ('PENDING','RUNNING','WAIT_RETRY','WAIT_BUDGET','BLOCKED') AND (item_id=@i OR kind='TRASH') ORDER BY op_id", ("@a", accountId), ("@i", itemId));
        var l = new List<OperationRow>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) l.Add(Read(r));
        return l;
    }

    public List<OperationRow> ByState(string state, string? accountId = null, int take = 200)
    {
        using var cmd = Cmd($"SELECT {Cols} FROM operations WHERE state=@s AND (@a IS NULL OR account_id=@a) ORDER BY op_id LIMIT @n", ("@s", state), ("@a", accountId), ("@n", take));
        var l = new List<OperationRow>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) l.Add(Read(r));
        return l;
    }

    private bool IsDescendant(long item, long folder)
    {
        using var cmd = Cmd("WITH RECURSIVE up(id) AS (SELECT parent_item_id FROM items WHERE item_id=@i UNION ALL SELECT i.parent_item_id FROM items i JOIN up ON i.item_id=up.id WHERE i.parent_item_id IS NOT NULL) SELECT count(*) FROM up WHERE id=@f",
            ("@i", item), ("@f", folder));
        return (long)cmd.ExecuteScalar()! > 0;
    }

    /// <summary>Adds an op after applying the coalescing rules of spec 15.3. Returns the op id that now carries the intent (0 = nothing left to do).</summary>
    public long Enqueue(string accountId, OpKind kind, long itemId, JsonObject payload, long? dependsOn = null, DateTimeOffset? notBefore = null)
    {
        var live = LiveRelevantTo(accountId, itemId);
        var pending = live.Select(o => new QueueOp(o.OpId, o.Kind, o.ItemId, o.State, o.NextAttempt, o.DependsOn)).ToList();
        var incoming = new QueueOp(0, kind, itemId, OpState.Pending, null, dependsOn);
        var res = QueueCoalescer.Coalesce(pending, incoming, IsDescendant);

        foreach (var id in res.Cancel) SetState(id, OpState.Cancelled, "coalesced");

        if (res.Updated is { } merged)
        {
            var existing = live.First(o => o.OpId == merged.OpId);
            var p = JsonNode.Parse(existing.Payload)!.AsObject();
            foreach (var (k, v) in payload) { if (v is null) continue; if (k == "oldParentItemId" && p.ContainsKey(k)) continue; p[k] = v.DeepClone(); }
            using var cmd = Cmd("UPDATE operations SET kind=@k,payload=@p,updated_at=@t WHERE op_id=@i", ("@k", KindNames[merged.Kind]), ("@p", p.ToJsonString()), ("@t", Now()), ("@i", merged.OpId));
            cmd.ExecuteNonQuery();
            return merged.OpId;
        }
        if (!res.Enqueue) return 0;

        using var ins = Cmd("INSERT INTO operations(account_id,kind,item_id,payload,depends_on,state,next_attempt,idempotency_key,created_at,updated_at) VALUES(@a,@k,@i,@p,@d,'PENDING',@n,@key,@t,@t) RETURNING op_id",
            ("@a", accountId), ("@k", KindNames[kind]), ("@i", itemId), ("@p", payload.ToJsonString()), ("@d", dependsOn), ("@n", notBefore?.ToUnixTimeSeconds()), ("@key", Guid.NewGuid().ToString()), ("@t", Now()));
        return (long)ins.ExecuteScalar()!;
    }

    public long? LiveCreateOpFor(string accountId, long itemId)
    {
        using var cmd = Cmd("SELECT op_id FROM operations WHERE account_id=@a AND item_id=@i AND kind IN ('CREATE_FOLDER','UPLOAD_NEW') AND state IN ('PENDING','RUNNING','WAIT_RETRY','WAIT_BUDGET','BLOCKED') ORDER BY op_id LIMIT 1", ("@a", accountId), ("@i", itemId));
        return cmd.ExecuteScalar() as long?;
    }

    public void CancelLiveFor(long itemId, params OpKind[] kinds)
    {
        var names = string.Join(",", kinds.Select(k => $"'{KindNames[k]}'"));
        using var cmd = Cmd($"UPDATE operations SET state='CANCELLED',updated_at=@t WHERE item_id=@i AND kind IN ({names}) AND state IN ('PENDING','WAIT_RETRY','WAIT_BUDGET','BLOCKED')", ("@t", Now()), ("@i", itemId));
        cmd.ExecuteNonQuery();
    }

    public bool HasLiveUpload(long itemId, bool includeRunning)
    {
        var states = includeRunning ? "'PENDING','WAIT_RETRY','WAIT_BUDGET','BLOCKED','RUNNING'" : "'PENDING','WAIT_RETRY','WAIT_BUDGET','BLOCKED'";
        using var cmd = Cmd($"SELECT count(*) FROM operations WHERE item_id=@i AND kind IN ('UPLOAD_NEW','UPLOAD_UPDATE') AND state IN ({states})", ("@i", itemId));
        return (long)cmd.ExecuteScalar()! > 0;
    }

    public void SetState(long opId, OpState state, string? error = null, DateTimeOffset? next = null, bool bumpAttempt = false)
    {
        using var cmd = Cmd("UPDATE operations SET state=@s,last_error=COALESCE(@e,last_error),next_attempt=@n,attempts=attempts+@b,updated_at=@t WHERE op_id=@i",
            ("@s", StateNames[state]), ("@e", error), ("@n", next?.ToUnixTimeSeconds()), ("@b", bumpAttempt ? 1 : 0), ("@t", Now()), ("@i", opId));
        cmd.ExecuteNonQuery();
    }

    /// <summary>Atomically picks the next runnable op for a worker and marks it RUNNING.</summary>
    private static readonly string[] MetadataKinds = ["CREATE_FOLDER", "RENAME", "MOVE", "TRASH", "UNTRASH"];
    private static readonly string[] UploadKinds = ["UPLOAD_NEW", "UPLOAD_UPDATE", "XACCOUNT_COPY"];

    // Same rules as QueueScheduler.PickNext (not paused, due, right kind of worker, dependency done, oldest live op of its item), but decided by the
    // database with indexes instead of loading every live op: with hundreds of thousands queued, loading them all per claim starved the workers.
    private const string NextRunnable = @"
        SELECT o.op_id FROM operations o
        WHERE o.account_id=@a AND o.kind=@k AND o.state IN ('PENDING','WAIT_RETRY','WAIT_BUDGET')
          AND (o.next_attempt IS NULL OR o.next_attempt<=@n)
          AND (o.depends_on IS NULL OR EXISTS (SELECT 1 FROM operations d WHERE d.op_id=o.depends_on AND d.state='DONE'))
          AND NOT EXISTS (SELECT 1 FROM operations p WHERE p.item_id=o.item_id AND p.op_id<o.op_id AND p.state IN ('PENDING','RUNNING','WAIT_RETRY','WAIT_BUDGET','BLOCKED'))
        ORDER BY o.op_id LIMIT 1";

    /// <summary>Atomically picks the next runnable op for a worker and marks it RUNNING. Losing a race to another worker just tries the next op.</summary>
    public OperationRow? Claim(string accountId, DateTimeOffset now, bool accountPaused, bool metadataWorker)
    {
        if (accountPaused) return null;
        var kinds = metadataWorker ? MetadataKinds : UploadKinds;
        for (var attempt = 0; attempt < 12; attempt++)
        {
            long? best = null;
            foreach (var k in kinds)
            {
                using var q = Cmd(NextRunnable, ("@a", accountId), ("@k", k), ("@n", now.ToUnixTimeSeconds()));
                if (q.ExecuteScalar() is long id && (best is null || id < best)) best = id;
            }
            if (best is null) return null;
            using var upd = Cmd("UPDATE operations SET state='RUNNING',updated_at=@t WHERE op_id=@i AND state IN ('PENDING','WAIT_RETRY','WAIT_BUDGET')", ("@t", Now()), ("@i", best.Value));
            if (upd.ExecuteNonQuery() == 1) return Get(best.Value);
        }
        return null;
    }

    public void SetUploadSession(long opId, string? uri, long offset, long total)
    {
        using var cmd = Cmd("UPDATE operations SET upload_session_uri=@u,upload_offset=@o,bytes_total=@t,updated_at=@n WHERE op_id=@i", ("@u", uri), ("@o", offset), ("@t", total), ("@n", Now()), ("@i", opId));
        cmd.ExecuteNonQuery();
    }

    public void SetProgress(long opId, long done)
    {
        using var cmd = Cmd("UPDATE operations SET bytes_done=@d,upload_offset=@d,updated_at=@n WHERE op_id=@i", ("@d", done), ("@n", Now()), ("@i", opId));
        cmd.ExecuteNonQuery();
    }

    public void UpdatePayload(long opId, JsonObject payload)
    {
        using var cmd = Cmd("UPDATE operations SET payload=@p,updated_at=@n WHERE op_id=@i", ("@p", payload.ToJsonString()), ("@n", Now()), ("@i", opId));
        cmd.ExecuteNonQuery();
    }

    /// <summary>Startup step 4: RUNNING -> PENDING (session URI and offset are kept).</summary>
    public int RecoverRunning()
    {
        using var cmd = Cmd("UPDATE operations SET state='PENDING' WHERE state='RUNNING'");
        return cmd.ExecuteNonQuery();
    }

    /// <summary>Quota refresh showed space: BLOCKED ops become PENDING.</summary>
    public int UnblockAccount(string accountId)
    {
        using var cmd = Cmd("UPDATE operations SET state='PENDING' WHERE state='BLOCKED' AND account_id=@a", ("@a", accountId));
        return cmd.ExecuteNonQuery();
    }

    /// <summary>DONE rows older than 7 days are deleted (spec 15.2).</summary>
    /// <summary>Writes one history row for a finished op (spec 7 history). No-op while the op is still live.</summary>
    public void WriteHistory(long opId)
    {
        using var cmd = Cmd("INSERT INTO history(account_id,ts,kind,path,bytes,result,message) SELECT o.account_id,@t,o.kind,(SELECT i.win_name FROM items i WHERE i.item_id=o.item_id),COALESCE(o.bytes_total,0),o.state,o.last_error FROM operations o WHERE o.op_id=@i AND o.state IN ('DONE','FAILED','CANCELLED')",
            ("@t", Now()), ("@i", opId));
        cmd.ExecuteNonQuery();
    }

    /// <summary>Latest upload op of an item (any state), or null.</summary>
    public (long OpId, OpState State)? LatestUpload(long itemId)
    {
        using var cmd = Cmd("SELECT op_id,state FROM operations WHERE item_id=@i AND kind IN ('UPLOAD_NEW','UPLOAD_UPDATE') ORDER BY op_id DESC LIMIT 1", ("@i", itemId));
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetInt64(0), StateOf(r.GetString(1))) : null;
    }

    /// <summary>A move-guarded TRASH waits for the copy's upload once that upload exists (spec 16.2).</summary>
    public int LinkGuards(long guardItemId, long uploadOpId)
    {
        using var cmd = Cmd("UPDATE operations SET depends_on=@u,updated_at=@t WHERE kind='TRASH' AND state IN ('PENDING','WAIT_RETRY','WAIT_BUDGET','BLOCKED') AND depends_on IS NULL AND json_extract(payload,'$.guardItemId')=@g",
            ("@u", uploadOpId), ("@t", Now()), ("@g", guardItemId));
        return cmd.ExecuteNonQuery();
    }

    /// <summary>Live ops of this account whose dependency ended FAILED or CANCELLED and so can never run.</summary>
    public List<(OperationRow Op, OpState DependencyState)> BrokenDependencies(string accountId)
    {
        var colsO = string.Join(",", Cols.Split(',').Select(x => "o." + x));
        using var cmd = Cmd($"SELECT {colsO}, d.state FROM operations o JOIN operations d ON d.op_id=o.depends_on WHERE o.account_id=@a AND o.state IN ('PENDING','WAIT_RETRY','WAIT_BUDGET','BLOCKED') AND d.state IN ('FAILED','CANCELLED')", ("@a", accountId));
        var l = new List<(OperationRow, OpState)>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) l.Add((Read(r), StateOf(r.GetString(15))));
        return l;
    }

    public bool AllDone(IEnumerable<long> opIds, out bool anyBroken)
    {
        var done = true; anyBroken = false;
        foreach (var id in opIds)
        {
            var st = Get(id)?.State;
            if (st is OpState.Failed or OpState.Cancelled) anyBroken = true;
            if (st != OpState.Done) done = false;
        }
        return done;
    }

    public int PurgeOldDone() { using var cmd = Cmd("DELETE FROM operations WHERE state='DONE' AND updated_at<@t", ("@t", Now() - 7 * 86400)); return cmd.ExecuteNonQuery(); }

    public (int Pending, int Running, int Failed, int Waiting) Counts(string accountId)
    {
        using var cmd = Cmd("SELECT SUM(state='PENDING'),SUM(state='RUNNING'),SUM(state='FAILED'),SUM(state IN ('WAIT_RETRY','WAIT_BUDGET','BLOCKED')) FROM operations WHERE account_id=@a", ("@a", accountId));
        using var r = cmd.ExecuteReader(); r.Read();
        int G(int i) => r.IsDBNull(i) ? 0 : r.GetInt32(i);
        return (G(0), G(1), G(2), G(3));
    }
}
