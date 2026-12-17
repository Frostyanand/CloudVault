using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using CloudVault.Contracts;
using CloudVault.Core.Cache;
using CloudVault.Core.Data;
using CloudVault.Core.Domain.Accounts;
using CloudVault.Core.Domain.Config;
using CloudVault.Core.Domain.Naming;
using CloudVault.Core.Domain.Queue;
using CloudVault.Core.Google;
using CloudVault.Core.Google.Auth;
using CloudVault.Core.Index;
using CloudVault.Core.Queue;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core;

/// <summary>The IPC surface (spec 19.2). Every method opens its own short database connection.</summary>
internal sealed class CoreService(CoreHost h) : ICoreApi
{
    private sealed record AddFlow(string FlowId, string AccountId, CancellationTokenSource Cts)
    {
        public string Client = "own"; public string Stage = "Starting"; public string? Email; public long Items; public bool Done; public string? Error;
    }
    private sealed record DeleteToken(string AccountId, HashSet<string> Ids, DateTimeOffset Expires);

    private readonly ConcurrentDictionary<string, AddFlow> _flows = new();
    private readonly ConcurrentDictionary<string, DeleteToken> _tokens = new();
    private Timer? _statusTimer, _rateTimer; private SqliteConnection? _rateConn;
    private long _lastUp, _lastDown; private double _upRate, _downRate;
    private readonly Dictionary<long, (long Done, DateTime At)> _lastProgress = new();
    public static readonly string Version = typeof(CoreService).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    private SqliteConnection Open() => Database.Open(h.DbPath);

    private static SqliteCommand Cmd(SqliteConnection c, string sql, params (string, object?)[] ps)
    { var cmd = c.CreateCommand(); cmd.CommandText = sql; foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value); return cmd; }
    private static long Scalar(SqliteConnection c, string sql, params (string, object?)[] ps) { using var cmd = Cmd(c, sql, ps); return Convert.ToInt64(cmd.ExecuteScalar() ?? 0); }
    private static void Exec(SqliteConnection c, string sql, params (string, object?)[] ps) { using var cmd = Cmd(c, sql, ps); cmd.ExecuteNonQuery(); }
    private static long NowS => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    // ---------- events ----------

    public void StartEvents()
    {
        _rateTimer = new Timer(_ =>
        {
            try
            {
                var c = _rateConn ??= Open();   // one long-lived connection: opening one every second costs CPU
                var up = Scalar(c, "SELECT COALESCE(SUM(bytes_done),0) FROM operations WHERE state='RUNNING' AND kind IN ('UPLOAD_NEW','UPLOAD_UPDATE')");
                var down = BlockCacheFile.BytesFetchedTotal;
                var du = Math.Max(0, up - _lastUp); var dd = Math.Max(0, down - _lastDown); _lastUp = up; _lastDown = down;
                _upRate = _upRate * 0.6 + du * 0.4; _downRate = _downRate * 0.6 + dd * 0.4;
                using var cmd = Cmd(c, "SELECT op_id,bytes_done,bytes_total FROM operations WHERE state='RUNNING' AND bytes_total>0");
                using var r = cmd.ExecuteReader(); var seen = new HashSet<long>();
                while (r.Read())
                {
                    var (id, done, total) = (r.GetInt64(0), r.IsDBNull(1) ? 0 : r.GetInt64(1), r.GetInt64(2)); seen.Add(id);
                    var now = DateTime.UtcNow; double rate = 0;
                    if (_lastProgress.TryGetValue(id, out var p)) rate = Math.Max(0, (done - p.Done) / Math.Max(0.25, (now - p.At).TotalSeconds));
                    _lastProgress[id] = (done, now);
                    h.Ipc?.Broadcast("TransferProgress", id, done, total, rate);
                }
                foreach (var k in _lastProgress.Keys.Where(k => !seen.Contains(k)).ToList()) _lastProgress.Remove(k);
            }
            catch (Exception) { _rateConn?.Dispose(); _rateConn = null; }
        }, null, 1000, 1000);
        _statusTimer = new Timer(_ => h.Ipc?.Broadcast("StatusChanged"), null, 4000, 4000);
    }

    // ---------- status ----------

    public Task<CoreStatus> GetStatusAsync() => Task.Run(() =>
    {
        using var c = Open();
        var warnings = new List<string>(h.ConfigWarnings);
        if (h.Auth is null && h.BuiltInAuth is null) warnings.Add("Import your Google OAuth client to add accounts.");
        using (var cmd = Cmd(c, "SELECT label,state FROM accounts WHERE state IN ('AUTH_REQUIRED','ERROR','FULL')"))
        using (var r = cmd.ExecuteReader()) while (r.Read()) warnings.Add($"{r.GetString(0)}: {r.GetString(1)}");
        var running = (int)Scalar(c, "SELECT count(*) FROM operations WHERE state='RUNNING' AND account_id IN (SELECT account_id FROM accounts)");
        var queued = (int)Scalar(c, "SELECT count(*) FROM operations WHERE state IN ('PENDING','WAIT_RETRY','WAIT_BUDGET','BLOCKED') AND account_id IN (SELECT account_id FROM accounts)");
        var failed = (int)Scalar(c, "SELECT count(*) FROM operations WHERE state='FAILED' AND account_id IN (SELECT account_id FROM accounts)");
        var conflicts = (int)Scalar(c, "SELECT count(*) FROM conflicts WHERE resolved=0");
        var crawling = Scalar(c, "SELECT count(*) FROM accounts WHERE state IN ('ADDING','CRAWLING')") > 0;
        return new CoreStatus(h.Letter, new SyncControl(c).GlobalPaused, Version, warnings, h.Mgr.CacheDirectory, running, queued, failed, conflicts, crawling, _upRate, _downRate);
    });

    public Task<IReadOnlyList<AccountInfo>> GetAccountsAsync() => Task.Run<IReadOnlyList<AccountInfo>>(() =>
    {
        using var c = Open(); var list = new List<AccountInfo>();
        var budget = (long)(h.Cfg.Upload.DailyBudgetGb * UploadBudget.Gb);
        var rows = new List<(string Id, string Label, string Email, string State, bool Paused, long Lim, long Use, long Drv, long Trash, string? Err)>();
        using (var cmd = Cmd(c, "SELECT account_id,label,email,state,paused,COALESCE(quota_limit,0),COALESCE(quota_usage,0),COALESCE(quota_drive,0),COALESCE(quota_trash,0),last_error FROM accounts WHERE state NOT IN ('ADDING') ORDER BY created_at"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) rows.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4) != 0, r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.GetInt64(8), r.IsDBNull(9) ? null : r.GetString(9)));
        foreach (var a in rows)
        {
            var since = NowS - 86400;
            var up = Scalar(c, "SELECT COALESCE(SUM(bytes),0) FROM upload_ledger WHERE account_id=@a AND ts>@s", ("@a", a.Id), ("@s", since));
            var oldest = Scalar(c, "SELECT COALESCE(MIN(ts),0) FROM upload_ledger WHERE account_id=@a AND ts>@s", ("@a", a.Id), ("@s", since));
            var resets = oldest == 0 ? 0 : Math.Max(0, oldest + 86400 - NowS);
            var q = (int)Scalar(c, "SELECT count(*) FROM operations WHERE account_id=@a AND state IN ('PENDING','WAIT_RETRY','WAIT_BUDGET','BLOCKED')", ("@a", a.Id));
            var run = (int)Scalar(c, "SELECT count(*) FROM operations WHERE account_id=@a AND state='RUNNING'", ("@a", a.Id));
            var fail = (int)Scalar(c, "SELECT count(*) FROM operations WHERE account_id=@a AND state='FAILED'", ("@a", a.Id));
            list.Add(new AccountInfo(a.Id, a.Label, a.Email, a.State, a.Paused, a.Lim, a.Use, a.Drv, a.Trash, up, budget, resets, q, run, fail, a.Err));
        }
        return list;
    });

    // ---------- sync control ----------

    public Task PauseAllAsync() => Task.Run(() => { using var c = Open(); new SyncControl(c).SetGlobalPaused(true); Changed(); });
    public Task ResumeAllAsync() => Task.Run(() => { using var c = Open(); new SyncControl(c).SetGlobalPaused(false); foreach (var id in h.Runtimes.Keys) new OperationRepository(c).UnblockAccount(id); SyncNowCore(null); Changed(); });
    public Task PauseAccountAsync(string accountId) => Task.Run(() => { using var c = Open(); new SyncControl(c).SetAccountPaused(accountId, true); Changed(accountId); });
    public Task ResumeAccountAsync(string accountId) => Task.Run(() => { using var c = Open(); new SyncControl(c).SetAccountPaused(accountId, false); SyncNowCore(accountId); Changed(accountId); });
    public Task SyncNowAsync(string? accountId) { SyncNowCore(accountId); return Task.CompletedTask; }
    private void SyncNowCore(string? accountId) { foreach (var rt in h.Runtimes.Values.Where(r => accountId is null || r.Id == accountId)) rt.Poller?.SoonAfterOwnOp(TimeSpan.Zero); }
    private void Changed(string? accountId = null) { if (accountId is not null) h.Ipc?.Broadcast("AccountChanged", accountId); h.Ipc?.Broadcast("StatusChanged"); }

    // ---------- accounts ----------

    public Task<bool> HasOAuthClientAsync() => Task.FromResult(h.Auth is not null);
    public Task<SignInOptions> GetSignInOptionsAsync() => Task.FromResult(new SignInOptions(h.BuiltInAuth is not null, h.Auth is not null));

    public Task ImportOAuthClientAsync(string jsonPath) => Task.Run(() =>
    {
        AccountAuthenticator.ParseClientJson(File.ReadAllText(jsonPath));      // throws a clear error for a wrong file
        ClientSecretStore.Import(h.DataDir, jsonPath); h.ReloadAuth(); Changed();
    });

    public Task<string> BeginAddAccountAsync(string client)
    {
        client = client == SignInMessages.BuiltIn ? SignInMessages.BuiltIn : SignInMessages.Own;
        if (h.AuthFor(client) is null) throw new InvalidOperationException(client == SignInMessages.BuiltIn ? "This version of CloudVault has no built-in Google sign-in. Import your own OAuth client instead." : "Import your Google OAuth client first.");
        var flow = new AddFlow(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString(), new CancellationTokenSource()) { Client = client };
        _flows[flow.FlowId] = flow;
        _ = Task.Run(() => AddAsync(flow));
        return Task.FromResult(flow.FlowId);
    }

    public Task<AddAccountProgress> GetAddAccountProgressAsync(string flowId) =>
        Task.FromResult(_flows.TryGetValue(flowId, out var f) ? new AddAccountProgress(f.FlowId, f.Stage, f.Email, f.Items, f.Done, f.Error) : new AddAccountProgress(flowId, "Unknown", null, 0, true, "Unknown sign-in flow."));

    public Task CancelAddAccountAsync(string flowId) { if (_flows.TryGetValue(flowId, out var f)) f.Cts.Cancel(); return Task.CompletedTask; }

    private async Task AddAsync(AddFlow f)
    {
        using var db = Open(); var now = NowS;
        try
        {
            Exec(db, "INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES(@a,@e,@e,'','ADDING',@t,@t)", ("@a", f.AccountId), ("@e", "pending-" + f.AccountId), ("@t", now));
            var store = new DpapiDataStore(f.AccountId, () => CoreHost.Blob(h.DbPath, f.AccountId), b => CoreHost.SaveBlob(h.DbPath, f.AccountId, b));
            Exec(db, "UPDATE accounts SET oauth_client=@k WHERE account_id=@a", ("@k", f.Client), ("@a", f.AccountId));
            f.Stage = "Waiting for you to sign in with Google (5 minute limit)";
            await h.AuthFor(f.Client)!.AuthorizeAsync(f.AccountId, store, null, f.Cts.Token).ConfigureAwait(false);
            f.Stage = "Reading account details";
            if (!await h.PrepareAccountAsync(f.AccountId, "pending", null, "CRAWLING").ConfigureAwait(false)) throw new InvalidOperationException("Sign-in did not complete.");
            var rt = h.Runtimes[f.AccountId];
            var about = await rt.Gateway.GetAboutAsync(f.Cts.Token).ConfigureAwait(false);
            f.Email = about.Email;
            if (Scalar(db, "SELECT count(*) FROM accounts WHERE google_user_id=@p", ("@p", about.PermissionId)) > 0) throw new InvalidOperationException("This Google account is already connected.");
            var root = await rt.Gateway.GetFileAsync("root", f.Cts.Token).ConfigureAwait(false);
            var label = UniqueLabel(db, about.Email.Split('@')[0]);
            Exec(db, "UPDATE accounts SET email=@e,label=@l,google_user_id=@p,root_file_id=@r,state='CRAWLING',quota_limit=@ql,quota_usage=@qu,quota_drive=@qd,quota_trash=@qt,quota_updated_at=@t,updated_at=@t WHERE account_id=@a",
                ("@e", about.Email), ("@l", label), ("@p", about.PermissionId), ("@r", root.Id), ("@ql", about.Limit), ("@qu", about.Usage), ("@qd", about.UsageInDrive), ("@qt", about.UsageInDriveTrash), ("@t", NowS), ("@a", f.AccountId));
            rt.Label = label; rt.RootId = root.Id;
            h.Ipc?.Broadcast("AccountChanged", f.AccountId);
            f.Stage = "Indexing your files";
            var crawl = new SqliteCrawlStore(db, f.AccountId, root.Id);
            await new Indexer(rt.Gateway, crawl, root.Id).CrawlAsync(new Progress<CrawlProgress>(p => { f.Items = p.Items; }), f.Cts.Token).ConfigureAwait(false);
            h.StartAccountWork(rt, crawled: true);
            f.Stage = "Done"; f.Done = true;
            h.Say($"Account added: {about.Email} as '{label}'");
            h.NotifyRoot(); Changed(f.AccountId);
            h.Ipc?.Broadcast("Notification", new NotificationInfo("info", "Account added", $"{about.Email} is now at {h.Letter}\\{label}", null));
        }
        catch (Exception e)
        {
            f.Error = SignInMessages.For(e, f.Client, SecretRedactor.Redact);
            f.Stage = "Failed"; f.Done = true;
            if (h.Runtimes.TryRemove(f.AccountId, out var rt)) { rt.Stop(); if (rt.Workers is not null) await rt.Workers.StopAsync(); }
            try { PurgeAccountRows(db, f.AccountId); } catch (SqliteException) { }
            h.Log.Warning("add account failed: {Error}", f.Error);
        }
    }

    private static string UniqueLabel(SqliteConnection c, string wanted)
    {
        var clean = new string(wanted.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' or ' ' ? ch : '_').ToArray()).Trim().TrimEnd('.');
        if (clean.Length == 0) clean = "account";
        var label = clean;
        for (var i = 2; Scalar(c, "SELECT count(*) FROM accounts WHERE lower(label)=lower(@l)", ("@l", label)) > 0; i++) label = $"{clean}-{i}";
        return label;
    }

    public Task ReauthenticateAsync(string accountId) => Task.Run(async () =>
    {
        using var db = Open();
        var auth = h.AuthFor(h.ClientKindOf(accountId)) ?? throw new InvalidOperationException("The Google sign-in this account was added with is not available. Import that OAuth client again.");
        var email = Scalar0(db, "SELECT email FROM accounts WHERE account_id=@a", accountId);
        var perm = Scalar0(db, "SELECT google_user_id FROM accounts WHERE account_id=@a", accountId);
        var old = CoreHost.Blob(h.DbPath, accountId);
        var store = new DpapiDataStore(accountId, () => CoreHost.Blob(h.DbPath, accountId), b => CoreHost.SaveBlob(h.DbPath, accountId, b));
        try
        {
            using var signIn = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            await auth.AuthorizeAsync(accountId, store, email, signIn.Token).ConfigureAwait(false);
            var label = Scalar0(db, "SELECT label FROM accounts WHERE account_id=@a", accountId); var root = Scalar0(db, "SELECT root_file_id FROM accounts WHERE account_id=@a", accountId);
            if (h.Runtimes.TryRemove(accountId, out var oldRt)) { oldRt.Stop(); if (oldRt.Workers is not null) await oldRt.Workers.StopAsync(); }
            await h.PrepareAccountAsync(accountId, label!, root, "ACTIVE");
            var rt = h.Runtimes[accountId];
            var about = await rt.Gateway.GetAboutAsync(default);
            if (about.PermissionId != perm) { CoreHost.SaveBlob(h.DbPath, accountId, old); throw new InvalidOperationException("That is a different Google account. Sign in with " + email + "."); }
            new SyncControl(db).SetState(accountId, "ACTIVE", null);
            new OperationRepository(db).UnblockAccount(accountId);
            h.StartAccountWork(rt, crawled: true); Changed(accountId);
        }
        catch (Exception e)
        {
            h.Log.Warning("re-authentication failed: {Error}", SecretRedactor.Redact(e.Message));
            h.Ipc?.Broadcast("Notification", new NotificationInfo("warning", "Sign-in failed", SecretRedactor.Redact(e.Message), "accounts"));
        }
    });

    private static string? Scalar0(SqliteConnection c, string sql, string a) { using var cmd = Cmd(c, sql, ("@a", a)); return cmd.ExecuteScalar() as string; }

    public Task<DisconnectPreview> PreviewDisconnectAsync(string accountId) => Task.Run(() =>
    {
        using var c = Open();
        var label = Scalar0(c, "SELECT label FROM accounts WHERE account_id=@a", accountId) ?? "";
        var names = new List<string>(); long bytes = 0;
        using (var cmd = Cmd(c, "SELECT i.win_name, COALESCE(i.size,0) FROM local_files l JOIN items i ON i.item_id=l.item_id WHERE i.account_id=@a AND l.dirty=1 LIMIT 200", ("@a", accountId)))
        using (var r = cmd.ExecuteReader()) while (r.Read()) { names.Add(r.GetString(0)); bytes += r.GetInt64(1); }
        var total = (int)Scalar(c, "SELECT count(*) FROM local_files l JOIN items i ON i.item_id=l.item_id WHERE i.account_id=@a AND l.dirty=1", ("@a", accountId));
        var cached = Scalar(c, "SELECT COALESCE(SUM(f.bytes_present),0) FROM cache_files f JOIN items i ON i.item_id=f.item_id WHERE i.account_id=@a", ("@a", accountId));
        return new DisconnectPreview(accountId, label, total, bytes, names, cached);
    });

    public Task DisconnectAsync(string accountId, bool discardUnsent) => Task.Run(async () =>
    {
        var pre = await PreviewDisconnectAsync(accountId);
        if (pre.UnsentFiles > 0 && !discardUnsent) throw new InvalidOperationException($"{pre.UnsentFiles} file(s) have not finished uploading. Wait for them or choose to discard them.");
        using var db = Open();
        new SyncControl(db).SetState(accountId, "DISCONNECTING", null);
        if (h.Runtimes.TryRemove(accountId, out var rt)) { rt.Stop(); if (rt.Workers is not null) await rt.Workers.StopAsync(); }
        var repo = new CacheRepository(db);
        var itemIds = new HashSet<long>();
        using (var cmd = Cmd(db, "SELECT item_id FROM items WHERE account_id=@a", ("@a", accountId))) using (var r = cmd.ExecuteReader()) while (r.Read()) itemIds.Add(r.GetInt64(0));
        foreach (var row in repo.All().Where(f => itemIds.Contains(f.ItemId)).ToList()) { var path = repo.Delete(row.ItemId); if (path is not null) try { File.Delete(path); } catch (IOException) { } }
        PurgeAccountRows(db, accountId);
        h.Say($"Account {pre.Label} disconnected.");
        h.NotifyRoot(); Changed(accountId);
    });

    private static void PurgeAccountRows(SqliteConnection db, string accountId)
    {
        using var tx = db.BeginTransaction();
        foreach (var sql in new[]
        {
            "DELETE FROM local_files WHERE item_id IN (SELECT item_id FROM items WHERE account_id=@a)",
            "DELETE FROM pins WHERE item_id IN (SELECT item_id FROM items WHERE account_id=@a)",
            "DELETE FROM conflicts WHERE item_id IN (SELECT item_id FROM items WHERE account_id=@a)",
            "DELETE FROM operations WHERE account_id=@a", "DELETE FROM upload_ledger WHERE account_id=@a", "DELETE FROM crawl_buffer WHERE account_id=@a",
            "DELETE FROM history WHERE account_id=@a", "UPDATE items SET parent_item_id=NULL WHERE account_id=@a",
            "DELETE FROM items WHERE account_id=@a", "DELETE FROM accounts WHERE account_id=@a",
        })
        { using var cmd = Cmd(db, sql, ("@a", accountId)); cmd.Transaction = tx; cmd.ExecuteNonQuery(); }
        tx.Commit();
    }

    public Task RenameAccountLabelAsync(string accountId, string label) => Task.Run(() =>
    {
        label = label.Trim();
        if (label.Length == 0 || label.Length > 80 || label.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || label.EndsWith('.')) throw new ArgumentException("Use letters, digits, spaces, - _ . only.");
        using var c = Open();
        if (Scalar(c, "SELECT count(*) FROM accounts WHERE lower(label)=lower(@l) AND account_id<>@a", ("@l", label), ("@a", accountId)) > 0) throw new ArgumentException("Another account already uses that name.");
        using var tx = c.BeginTransaction();
        using (var cmd = Cmd(c, "UPDATE accounts SET label=@l,updated_at=@t WHERE account_id=@a", ("@l", label), ("@t", NowS), ("@a", accountId))) { cmd.Transaction = tx; cmd.ExecuteNonQuery(); }
        using (var cmd = Cmd(c, "UPDATE items SET drive_name=@l,win_name=@l,win_name_key=@k WHERE account_id=@a AND parent_item_id IS NULL", ("@l", label), ("@k", NameMapper.Key(label)), ("@a", accountId))) { cmd.Transaction = tx; cmd.ExecuteNonQuery(); }
        tx.Commit();
        if (h.Runtimes.TryGetValue(accountId, out var rt)) rt.Label = label;
        h.NotifyRoot(); Changed(accountId);
    });

    // ---------- queue and history ----------

    public Task<QueuePage> GetQueueAsync(string? accountId, string? stateFilter, int skip, int take) => Task.Run(() =>
    {
        using var c = Open();
        var where = "WHERE 1=1"; var ps = new List<(string, object?)>();
        if (accountId is not null) { where += " AND o.account_id=@a"; ps.Add(("@a", accountId)); }
        where += stateFilter switch
        {
            "active" => " AND o.state IN ('PENDING','RUNNING','WAIT_RETRY','WAIT_BUDGET','BLOCKED')",
            "failed" => " AND o.state='FAILED'",
            "running" => " AND o.state='RUNNING'",
            null or "" or "all" => "",
            _ => " AND o.state=@s",
        };
        if (stateFilter is not (null or "" or "all" or "active" or "failed" or "running")) ps.Add(("@s", stateFilter));
        var total = (int)Scalar(c, $"SELECT count(*) FROM operations o {where}", ps.ToArray());
        ps.Add(("@take", Math.Clamp(take, 1, 500))); ps.Add(("@skip", Math.Max(0, skip)));
        var repo = new ItemRepository(c, "");
        var items = new List<QueueItem>();
        using var cmd = Cmd(c, $"SELECT o.op_id,o.account_id,o.kind,o.state,o.item_id,COALESCE(o.bytes_total,0),COALESCE(o.bytes_done,0),o.attempts,o.last_error,o.created_at FROM operations o {where} ORDER BY CASE o.state WHEN 'RUNNING' THEN 0 ELSE 1 END, o.op_id DESC LIMIT @take OFFSET @skip", ps.ToArray());
        using var r = cmd.ExecuteReader();
        while (r.Read()) items.Add(new QueueItem(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), repo.PathOf(r.GetInt64(4)) ?? "(removed)", r.GetInt64(5), r.GetInt64(6), r.GetInt32(7), r.IsDBNull(8) ? null : r.GetString(8), r.GetInt64(9)));
        return new QueuePage(items, total);
    });

    public Task RetryOperationAsync(long opId) => Task.Run(() =>
    {
        using var c = Open();
        Exec(c, "UPDATE operations SET state='PENDING',next_attempt=NULL,attempts=0,last_error=NULL,updated_at=@t WHERE op_id=@i AND state IN ('FAILED','WAIT_RETRY','WAIT_BUDGET','BLOCKED','CANCELLED')", ("@t", NowS), ("@i", opId));
        h.Ipc?.Broadcast("QueueChanged", "");
    });

    public Task CancelOperationAsync(long opId) => Task.Run(() =>
    {
        using var c = Open();
        if (Scalar(c, "SELECT count(*) FROM operations WHERE op_id=@i AND state='RUNNING'", ("@i", opId)) > 0) throw new InvalidOperationException("That transfer is running. Pause the account first, then cancel it.");
        new OperationRepository(c).SetState(opId, OpState.Cancelled, "cancelled by user");
        new OperationRepository(c).WriteHistory(opId);
        h.Ipc?.Broadcast("QueueChanged", "");
    });

    public Task<HistoryPage> GetHistoryAsync(string? accountId, int skip, int take) => Task.Run(() =>
    {
        using var c = Open(); var ps = new List<(string, object?)> { ("@s", NowS - 30 * 86400) };
        var where = "WHERE ts>@s"; if (accountId is not null) { where += " AND account_id=@a"; ps.Add(("@a", accountId)); }
        var total = (int)Scalar(c, $"SELECT count(*) FROM history {where}", ps.ToArray());
        ps.Add(("@take", Math.Clamp(take, 1, 500))); ps.Add(("@skip", Math.Max(0, skip)));
        var items = new List<HistoryItem>();
        using var cmd = Cmd(c, $"SELECT id,account_id,ts,kind,path,COALESCE(bytes,0),result,message FROM history {where} ORDER BY id DESC LIMIT @take OFFSET @skip", ps.ToArray());
        using var r = cmd.ExecuteReader();
        while (r.Read()) items.Add(new HistoryItem(r.GetInt64(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetInt64(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetInt64(5), r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7)));
        return new HistoryPage(items, total);
    });

    // ---------- cache and pins ----------

    private static long DirBytes(string dir) { try { return Directory.Exists(dir) ? new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0; } catch (IOException) { return 0; } }
    private static long FreeOn(string dir) { try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace; } catch { return 0; } }

    public Task<CacheStats> GetCacheStatsAsync() => Task.Run(() =>
    {
        var (total, _, pinned) = h.Mgr.Sizes();
        using var c = Open();
        return new CacheStats(h.Mgr.CacheDirectory, (long)(h.Cfg.Cache.MaxSizeGb * 1e9), total, pinned, DirBytes(Path.Combine(h.DataDir, "staging")), FreeOn(h.Mgr.CacheDirectory), Scalar(c, "SELECT count(*) FROM cache_files"));
    });

    private static ItemRow? ResolvePath(SqliteConnection c, string windowsPath)
    {
        var p = windowsPath.Trim();
        if (p.Length >= 2 && p[1] == ':') p = p[2..];
        var parts = p.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        var repo = new ItemRepository(c, "");
        var cur = repo.LookupRoot(parts[0]);
        for (var i = 1; i < parts.Length && cur is not null; i++) cur = repo.Lookup(cur.ItemId, parts[i]);
        return cur;
    }

    public Task<PinPreview> PreviewPinAsync(string windowsPath) => Task.Run(() =>
    {
        using var c = Open(); var it = ResolvePath(c, windowsPath) ?? throw new FileNotFoundException("Not found on the CloudVault drive.");
        var need = new CacheRepository(c).BytesToDownloadUnder(it.ItemId);
        var free = Math.Max(0, FreeOn(h.Mgr.CacheDirectory) - (long)(h.Cfg.Cache.MinFreeDiskGb * 1e9));
        return new PinPreview(need, free, need <= free, need <= free ? null : "Not enough free disk space on the cache drive.");
    });

    public async Task PinAsync(string windowsPath)
    {
        var prev = await PreviewPinAsync(windowsPath);
        if (!prev.Allowed) throw new InvalidOperationException(prev.Message);
        using var c = Open(); var it = ResolvePath(c, windowsPath)!;
        new CacheRepository(c).Pin(it.ItemId, it.IsFolder); Changed();
    }

    public Task UnpinAsync(string windowsPath) => Task.Run(() =>
    {
        using var c = Open(); var it = ResolvePath(c, windowsPath) ?? throw new FileNotFoundException("Not found on the CloudVault drive.");
        new CacheRepository(c).Unpin(it.ItemId); Changed();
    });

    public Task<IReadOnlyList<PinInfo>> GetPinsAsync() => Task.Run<IReadOnlyList<PinInfo>>(() =>
    {
        using var c = Open(); var repo = new CacheRepository(c); var items = new ItemRepository(c, "");
        return repo.Pins().Select(p =>
        {
            var pr = repo.PinProgress(p.ItemId); var pid = Scalar(c, "SELECT pin_id FROM pins WHERE item_id=@i", ("@i", p.ItemId));
            return new PinInfo(pid, p.ItemId, items.PathOf(p.ItemId) ?? "(removed)", p.Recursive, pr.Total, pr.Cached, p.CreatedAt);
        }).ToList();
    });

    public Task FreeUpSpaceAsync(string windowsPath) => Task.Run(() =>
    {
        using var c = Open(); var it = ResolvePath(c, windowsPath) ?? throw new FileNotFoundException("Not found on the CloudVault drive.");
        h.Mgr.FreeUnder(new CacheRepository(c).Subtree(it.ItemId)); Changed();
    });

    public Task<PathStatus> GetPathStatusAsync(string windowsPath) => Task.Run(() =>
    {
        using var c = Open(); var it = ResolvePath(c, windowsPath);
        if (it is null) return new PathStatus(false, false, false, false, 0, null);
        var repo = new CacheRepository(c); var ids = it.IsFolder ? repo.Subtree(it.ItemId) : [it.ItemId];
        var dirty = ids.Any(id => Scalar(c, "SELECT count(*) FROM local_files WHERE item_id=@i AND dirty=1", ("@i", id)) > 0);
        var (total, cached) = repo.PinProgress(it.ItemId);
        return new PathStatus(true, it.IsFolder, repo.IsPinned(it.ItemId), dirty, total == 0 ? 1 : (double)cached / total, it.AccountId);
    });

    // ---------- conflicts, recovered, trash ----------

    public Task<IReadOnlyList<ConflictInfo>> GetConflictsAsync() => Task.Run<IReadOnlyList<ConflictInfo>>(() =>
    {
        using var c = Open(); var items = new ItemRepository(c, ""); var list = new List<ConflictInfo>();
        using var cmd = Cmd(c, "SELECT conflict_id,item_id,conflict_item_id,reason,detected_at FROM conflicts WHERE resolved=0 ORDER BY conflict_id DESC");
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new ConflictInfo(r.GetInt64(0), r.GetInt64(1), items.PathOf(r.GetInt64(1)) ?? "(removed)", r.GetString(3), r.GetInt64(4), r.IsDBNull(2) ? null : items.PathOf(r.GetInt64(2))));
        return list;
    });

    public Task ResolveConflictAsync(long conflictId, ConflictChoice choice) => Task.Run(() =>
    {
        using var c = Open(); var items = new ItemRepository(c, "");
        long itemId, copyId;
        using (var cmd = Cmd(c, "SELECT item_id,COALESCE(conflict_item_id,0) FROM conflicts WHERE conflict_id=@i AND resolved=0", ("@i", conflictId)))
        using (var r = cmd.ExecuteReader()) { if (!r.Read()) throw new InvalidOperationException("That conflict is already resolved."); itemId = r.GetInt64(0); copyId = r.GetInt64(1); }
        var copy = copyId == 0 ? null : items.GetById(copyId); var orig = items.GetById(itemId);
        var ops = new OperationRepository(c);
        switch (choice)
        {
            case ConflictChoice.KeepBoth: break;
            case ConflictChoice.KeepTheirs:
                if (copy?.DriveId is not null) ops.Enqueue(copy.AccountId, OpKind.Trash, copy.ItemId, new JsonObject { ["driveId"] = copy.DriveId });
                break;
            case ConflictChoice.KeepMine:
                if (copy is null || orig is null) throw new InvalidOperationException("The conflict copy no longer exists.");
                h.Writes.ReplaceContent(orig, copy);
                break;
        }
        Exec(c, "UPDATE conflicts SET resolved=1 WHERE conflict_id=@i", ("@i", conflictId));
        Changed();
    });

    public Task<IReadOnlyList<RecoveredFile>> GetRecoveredFilesAsync() => Task.Run<IReadOnlyList<RecoveredFile>>(() =>
    {
        var dir = Path.Combine(h.DataDir, "staging", "recovered");
        if (!Directory.Exists(dir)) return [];
        return new DirectoryInfo(dir).EnumerateFiles().OrderByDescending(f => f.LastWriteTimeUtc).Select(f => new RecoveredFile(f.Name, f.FullName, f.Length, new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeSeconds())).ToList();
    });

    private AccountRuntime Rt(string accountId) => h.Runtimes.TryGetValue(accountId, out var rt) ? rt : throw new InvalidOperationException("This account is not signed in.");

    public Task<TrashPage> ListTrashAsync(string accountId, string? pageToken) => Task.Run(async () =>
    {
        var page = await Rt(accountId).Gateway.ListTrashedAsync(pageToken, default).ConfigureAwait(false);
        return new TrashPage(page.Files.Select(f => new TrashEntry(f.Id, f.Name, f.Size, f.ModifiedTime?.ToUnixTimeSeconds(), f.IsFolder)).ToList(), page.NextPageToken);
    });

    public Task RestoreFromTrashAsync(string accountId, string driveId) => Task.Run(async () =>
    {
        await Rt(accountId).Gateway.UpdateMetadataAsync(driveId, new MetadataPatch(Trashed: false), default).ConfigureAwait(false);
        SyncNowCore(accountId);
    });

    public Task<DeletePreview> PreviewDeleteForeverAsync(string accountId, IReadOnlyList<string> driveIds) => Task.Run(async () =>
    {
        var rt = Rt(accountId); var names = new List<string>(); long bytes = 0;
        foreach (var id in driveIds.Take(500)) { var f = await rt.Gateway.GetFileAsync(id, default).ConfigureAwait(false); if (!f.Trashed) throw new InvalidOperationException($"'{f.Name}' is not in the Trash."); names.Add(f.Name); bytes += f.Size; }
        foreach (var k in _tokens.Where(t => t.Value.Expires < DateTimeOffset.UtcNow).Select(t => t.Key).ToList()) _tokens.TryRemove(k, out _);
        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        _tokens[token] = new DeleteToken(accountId, driveIds.ToHashSet(), DateTimeOffset.UtcNow.AddSeconds(60));
        return new DeletePreview(token, names, bytes, 60);
    });

    public Task DeleteForeverAsync(string accountId, IReadOnlyList<string> driveIds, string confirmationToken) => Task.Run(async () =>
    {
        if (!_tokens.TryRemove(confirmationToken, out var t) || t.Expires < DateTimeOffset.UtcNow || t.AccountId != accountId || !t.Ids.SetEquals(driveIds))
            throw new InvalidOperationException("The confirmation expired. Review the list and confirm again.");
        var rt = Rt(accountId);
        foreach (var id in driveIds)
        {
            var f = await rt.Gateway.GetFileAsync(id, default).ConfigureAwait(false);
            if (!f.Trashed) throw new InvalidOperationException($"'{f.Name}' is no longer in the Trash; nothing was deleted for it.");   // re-check at the moment of deletion
            await rt.Gateway.DeleteForeverAsync(id, default).ConfigureAwait(false);
            using var c = Open();
            Exec(c, "INSERT INTO history(account_id,ts,kind,path,bytes,result,message) VALUES(@a,@t,'DELETE_FOREVER',@p,@b,'DONE','deleted permanently by user')", ("@a", accountId), ("@t", NowS), ("@p", f.Name), ("@b", f.Size));
        }
    });

    public Task<MoveSummary> MoveToAccountAsync(IReadOnlyList<string> windowsPaths, string targetAccountId, string targetFolderPath) => Task.Run(() =>
    {
        using var c = Open();
        var target = ResolvePath(c, targetFolderPath) ?? throw new FileNotFoundException("The destination folder was not found.");
        if (target.AccountId != targetAccountId) throw new InvalidOperationException("That folder is not in the chosen account.");
        var ids = windowsPaths.Select(p => ResolvePath(c, p)?.ItemId ?? throw new FileNotFoundException("Not found on the CloudVault drive: " + p)).ToList();
        var plan = new CrossAccountMover(c, h.AccountFree).Plan(ids, target.ItemId, deleteSource: true);
        h.Log.Information("move to account: {Files} file(s), {Folders} folder(s), {Bytes} bytes queued", plan.Files, plan.Folders, plan.Bytes);
        h.Ipc?.Broadcast("QueueChanged", "");
        return new MoveSummary(plan.Files, plan.Folders, plan.Bytes, plan.Skipped, plan.SkippedNames);
    });

    // ---------- settings and diagnostics ----------

    public Task<CloudVaultConfig> GetSettingsAsync() => Task.FromResult(h.Cfg);

    public Task<CacheLocationCheck> CheckCacheLocationAsync(string directory) => Task.Run(() =>
    {
        bool? ntfs = null; long? free = null;
        try { var di = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory))!); ntfs = di.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase); free = di.AvailableFreeSpace; } catch { }
        var errors = CacheSettingsValidator.Validate(directory, h.Cfg.Cache.MaxSizeGb, h.Cfg.Cache.MinFreeDiskGb, h.Letter ?? "", ntfs, free).ToList();
        if (errors.Count == 0)
        {
            try
            {
                Directory.CreateDirectory(directory);
                var probe = Path.Combine(directory, ".cv-probe-" + Guid.NewGuid().ToString("N"));
                using (SparseFile.Create(probe, 1024 * 1024)) { }
                File.Delete(probe);
            }
            catch (Exception e) { errors.Add("That folder is not usable: " + e.Message); }
        }
        var max = CacheSettingsValidator.MaxSelectableGb(free ?? 0, h.Cfg.Cache.MinFreeDiskGb);
        return new CacheLocationCheck(errors.Count == 0, errors.Count == 0 ? null : string.Join(" ", errors), free ?? 0, (long)max);
    });

    public Task<SettingsResult> UpdateSettingsAsync(CloudVaultConfig s) => Task.Run(() =>
    {
        var parsed = CloudVaultConfig.Parse(s.ToJson(), out var warns);
        var dirChanged = !string.Equals(parsed.Cache.Directory, h.Cfg.Cache.Directory, StringComparison.OrdinalIgnoreCase);
        if (dirChanged)
        {
            var chk = CheckCacheLocationAsync(parsed.Cache.Directory).GetAwaiter().GetResult();
            if (!chk.Ok) throw new ArgumentException(chk.Message);
        }
        if (dirChanged || parsed.Cache.MaxSizeGb != h.Cfg.Cache.MaxSizeGb || parsed.Cache.MinFreeDiskGb != h.Cfg.Cache.MinFreeDiskGb)
        {
            bool? ntfs = null; long? free = null;
            try { var di = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(parsed.Cache.Directory))!); ntfs = di.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase); free = di.AvailableFreeSpace; } catch { }
            var errs = CacheSettingsValidator.Validate(parsed.Cache.Directory, parsed.Cache.MaxSizeGb, parsed.Cache.MinFreeDiskGb, h.Letter ?? "", ntfs, free);
            if (errs.Count > 0) throw new ArgumentException(string.Join(" ", errs));
        }
        string Sect(object o) => JsonSerializer.Serialize(o);
        var restart = Sect(parsed.Mount) != Sect(h.Cfg.Mount) || Sect(parsed.Api) != Sect(h.Cfg.Api) || Sect(parsed.Upload) != Sect(h.Cfg.Upload) || Sect(parsed.SafeSave) != Sect(h.Cfg.SafeSave)
                      || parsed.Cache.StreamsPerFile != h.Cfg.Cache.StreamsPerFile || parsed.Cache.InitialChunkMb != h.Cfg.Cache.InitialChunkMb || parsed.Cache.MaxChunkMb != h.Cfg.Cache.MaxChunkMb || parsed.Cache.ReadAheadMb != h.Cfg.Cache.ReadAheadMb;
        if (dirChanged) h.Mgr.SetDirectory(parsed.Cache.Directory);
        var tmp = h.CfgPath + ".tmp"; File.WriteAllText(tmp, parsed.ToJson()); File.Move(tmp, h.CfgPath, overwrite: true);
        h.Cfg = parsed; h.ConfigWarnings = warns.ToList();
        Task.Run(() => { try { h.Mgr.Evict((long)(parsed.Cache.MaxSizeGb * 1e9), (long)(parsed.Cache.MinFreeDiskGb * 1e9), parsed.Cache.MaxAgeDays * 86400L); } catch { } });
        Changed();
        return new SettingsResult(warns, restart);
    });

    public Task<string> ExportDiagnosticsAsync() => Task.Run(() =>
    {
        var dir = Path.Combine(h.DataDir, "diagnostics"); Directory.CreateDirectory(dir);
        var zipPath = Path.Combine(dir, $"cloudvault-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var f in new DirectoryInfo(Path.Combine(h.DataDir, "logs")).EnumerateFiles().OrderByDescending(f => f.LastWriteTimeUtc).Take(5))
        {
            var e = zip.CreateEntry("logs/" + f.Name);
            using var src = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var dst = e.Open(); src.CopyTo(dst);
        }
        zip.CreateEntryFromFile(h.CfgPath, "config.json");
        using var c = Open();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"CloudVault {Version}  {DateTime.Now:u}  {Environment.OSVersion}");
        sb.AppendLine($"Mount {h.Letter}  cache {h.Mgr.CacheDirectory}");
        using (var cmd = Cmd(c, "SELECT label,state,COALESCE(last_error,''),(SELECT count(*) FROM items i WHERE i.account_id=a.account_id) FROM accounts a")) using (var r = cmd.ExecuteReader())
            while (r.Read()) sb.AppendLine($"account {r.GetString(0)}: {r.GetString(1)} items={r.GetInt64(3)} {SecretRedactor.Redact(r.GetString(2))}");
        using (var cmd = Cmd(c, "SELECT state,count(*) FROM operations GROUP BY state")) using (var r = cmd.ExecuteReader()) while (r.Read()) sb.AppendLine($"ops {r.GetString(0)}: {r.GetInt64(1)}");
        var en = zip.CreateEntry("summary.txt"); using (var w = new StreamWriter(en.Open())) w.Write(sb.ToString());
        return zipPath;
    });

    public Task<bool> GetStartAtLogonAsync() => Task.Run(StartupRegistrar.IsRegistered);
    public Task SetStartAtLogonAsync(bool enabled) => Task.Run(() =>
    {
        if (enabled) StartupRegistrar.Register(Environment.ProcessPath ?? throw new InvalidOperationException("unknown program path")); else StartupRegistrar.Unregister();
        h.Log.Information("start at logon {State}", enabled ? "enabled" : "disabled");
    });

    public Task OpenLogsFolderAsync() { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Path.Combine(h.DataDir, "logs")}\"") { UseShellExecute = true }); return Task.CompletedTask; }

    public Task ExitCoreAsync() { _ = Task.Run(async () => { await Task.Delay(300); h.Stop.Set(); }); return Task.CompletedTask; }
}
