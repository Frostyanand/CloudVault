using System.Collections.Concurrent;
using CloudVault.Contracts;
using CloudVault.Core.Cache;
using CloudVault.Core.Data;
using CloudVault.Core.Domain.Accounts;
using CloudVault.Core.Domain.Cache;
using CloudVault.Core.Domain.Config;
using CloudVault.Core.Domain.Queue;
using CloudVault.Core.FileSystem;
using CloudVault.Core.Google;
using CloudVault.Core.Google.Auth;
using CloudVault.Core.Google.Logging;
using CloudVault.Core.Index;
using CloudVault.Core.Ipc;
using CloudVault.Core.Queue;
using Fsp;
using Fsp.Interop;
using Microsoft.Data.Sqlite;
using Serilog;

namespace CloudVault.Core;

/// <summary>Everything one running account needs: gateway, health, workers, poller (spec 6, 8).</summary>
internal sealed class AccountRuntime(string id, string label, string rootId, DriveGateway gw, AccountHealth health)
{
    public string Id = id, Label = label, RootId = rootId; public DriveGateway Gateway = gw; public AccountHealth Health = health;
    public AccountWorkers? Workers; public PollScheduler? Poller; public Timer? QuotaTimer;
    public volatile bool SavedAsProblem;   // the database still says Offline/Problem (it is re-probed at start, so memory says Active)
    public void Stop() { Poller?.Dispose(); QuotaTimer?.Dispose(); }
}

/// <summary>Spec 6 startup sequence and shutdown. Everything long-running is started from here; <see cref="CoreService"/> drives it over IPC.</summary>
public sealed class CoreHost
{
    internal string DataDir = "", DbPath = "", CfgPath = "";
    internal CloudVaultConfig Cfg = new();
    internal List<string> ConfigWarnings = [];
    internal ILogger Log = null!;
    internal SqliteConnection Db = null!;
    internal SyncControl Sync = null!;
    internal CacheManager Mgr = null!;
    internal WriteService Writes = null!;
    internal FileSystemHost Host = null!;
    internal IpcServer? Ipc;
    internal AccountAuthenticator? Auth;          // the client the user imported ("own")
    internal AccountAuthenticator? BuiltInAuth;   // the client shipped with this build ("builtin"), if any
    internal AccountAuthenticator? AuthFor(string kind) => kind == CloudVault.Core.Google.Auth.SignInMessages.BuiltIn ? BuiltInAuth : Auth;
    internal string ClientKindOf(string accountId)
    {
        using var c = Database.Open(DbPath); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT oauth_client FROM accounts WHERE account_id=@a"; cmd.Parameters.AddWithValue("@a", accountId);
        return cmd.ExecuteScalar() as string ?? CloudVault.Core.Google.Auth.SignInMessages.Own;
    }
    internal string? Letter;
    internal readonly ConcurrentDictionary<string, AccountRuntime> Runtimes = new();
    internal readonly ManualResetEventSlim Stop = new();
    internal bool Dev;
    internal bool NoTray;
    internal BandwidthLimiter DownLimiter = null!, UpLimiter = null!;
    private readonly object _dbLock = new();

    public static async Task<int> RunAsync(string dataDir, string? clientJsonFallback, string? cacheOverride, bool dev = false, bool noTray = false)
        => await new CoreHost { NoTray = noTray }.RunInstanceAsync(dataDir, clientJsonFallback, cacheOverride, dev);

    internal void Say(string m) { Log.Information("{Message}", m); Console.WriteLine(m); }

    private async Task<int> RunInstanceAsync(string dataDir, string? clientJsonFallback, string? cacheOverride, bool dev)
    {
        Dev = dev; DataDir = dataDir;
        // 1. single instance
        using var mutex = new Mutex(true, @"Local\CloudVault.Core", out var first);
        if (!first) { Console.WriteLine("CloudVault Core is already running."); return 0; }

        // 2. config + folders
        Directory.CreateDirectory(dataDir);
        CfgPath = Path.Combine(dataDir, "config.json");
        Cfg = CloudVaultConfig.Parse(File.Exists(CfgPath) ? File.ReadAllText(CfgPath) : null, out var warnings);
        ConfigWarnings = warnings.ToList();
        if (cacheOverride is not null) Cfg.Cache.Directory = cacheOverride;
        if (!File.Exists(CfgPath) || cacheOverride is not null) File.WriteAllText(CfgPath, Cfg.ToJson());
        Log = LogSetup.Create(Path.Combine(dataDir, "logs"), "core", Cfg.Logging.Level, Cfg.Logging.RetainDays);
        foreach (var w in warnings) Log.Warning("config: {Warning}", w);
        foreach (var d in new[] { Cfg.Cache.Directory, Path.Combine(dataDir, "staging"), Path.Combine(dataDir, "backup") }) Directory.CreateDirectory(d);

        // 3-4. database, integrity, recovery
        DbPath = Path.Combine(dataDir, "cloudvault.db");
        var opened = StartupRecovery.OpenDatabase(DbPath, Path.Combine(dataDir, "backup"));
        if (opened.Restored) Say("Database was damaged: restored the latest backup.");
        if (opened.StartedEmpty) Say("Database was damaged and no backup worked: starting empty, accounts will re-crawl.");
        Db = opened.Connection;
        using var _db = Db;
        var report = StartupRecovery.Recover(Db, Path.Combine(dataDir, "staging"), Cfg.Cache.Directory);
        Log.Information("recovery {@Report}", report);
        if (report.FinishedStagingRemoved > 0) Log.Information("removed {N} leftover staging copy(ies) of finished uploads", report.FinishedStagingRemoved);
        if (report.OrphanStagingFiles > 0) Say($"{report.OrphanStagingFiles} unrecognised staging file(s) moved to staging\\recovered.");
        StartupRecovery.Backup(Db, Path.Combine(dataDir, "backup"));
        Sync = new SyncControl(Db);

        // 5. accounts and credentials (no network yet)
        if (clientJsonFallback is not null && !ClientSecretStore.Exists(dataDir)) { ClientSecretStore.Import(dataDir, clientJsonFallback); Say("OAuth client imported (encrypted)."); }
        ReloadAuth();
        var accounts = new List<(string Id, string Label, string? Root, string State, bool Crawled)>();
        using (var cmd = Db.CreateCommand())
        {
            cmd.CommandText = "SELECT account_id,label,root_file_id,state,crawl_state='DONE' FROM accounts WHERE state<>'ADDING'";
            using var r = cmd.ExecuteReader(); while (r.Read()) accounts.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.GetInt64(4) != 0));
        }
        foreach (var (id, label, root, state, crawled) in accounts) await PrepareAccountAsync(id, label, root, state);

        // 6. mount from the existing index
        DownLimiter = new BandwidthLimiter(() => (long)Cfg.Bandwidth.DownloadKBps * 1024);
        UpLimiter = new BandwidthLimiter(() => (long)Cfg.Bandwidth.UploadKBps * 1024);
        var cacheOpt = new BlockCacheOptions { Limiter = DownLimiter, InitialChunkMb = Cfg.Cache.InitialChunkMb, MaxChunkMb = Cfg.Cache.MaxChunkMb, SmallFileMb = Cfg.Cache.SmallFileMb, StreamsPerFile = Cfg.Cache.StreamsPerFile, ReadAheadMb = Cfg.Cache.ReadAheadMb };
        Mgr = new CacheManager(Cfg.Cache.Directory, id => Runtimes.TryGetValue(id, out var rt) ? new HealthGatedSource(new GatewayRangeSource(rt.Gateway), rt.Health) : null, cacheOpt, DbPath, Cfg.Api.DownloadStreamsPerAccount) { Log = m => Log.Information(m), MaxCacheBytes = () => (long)(Cfg.Cache.MaxSizeGb * 1e9), KeepFinishedUploads = () => Cfg.Cache.KeepFinishedUploads };
        using var writeConn = Database.Open(DbPath);
        var wo = new WriteOptions(Path.Combine(dataDir, "staging"), TimeSpan.FromSeconds(Cfg.Upload.DebounceSeconds), TimeSpan.FromSeconds(Cfg.SafeSave.HoldWindowSeconds),
            TimeSpan.FromSeconds(Cfg.SafeSave.OrphanTempSeconds), Cfg.Upload.TempPatterns, Cfg.Upload.NeverCreate.Concat(["$RECYCLE.BIN", "System Volume Information"]).ToArray());
        Writes = new WriteService(writeConn, "", wo, Mgr) { Trace = m => Log.Debug("[write] {Message}", m), Adopt = Mgr.AdoptUpload, WasFullyReadRecently = it => Mgr.WasFullyReadRecently(it.ItemId, Cfg.MoveGuard.WindowSeconds), MoveGuardWindow = TimeSpan.FromSeconds(Cfg.MoveGuard.WindowSeconds) };
        Log.Information("cache: {N} orphan entries cleaned", Mgr.CleanOrphans());
        var fs = new CloudVaultFileSystem(new ReadPool(DbPath), Mgr, new QuotaSpace(DbPath), Mgr.IsFullyCached, Cfg.Mount.VolumeLabel, Writes, AccountFree, Cfg.Attributes.MarkUncachedOffline, Cfg.Attributes.UseRecallOnDataAccess);
        var saved = Setting(Db, "mount_letter");
        Letter = DriveLetterPicker.Choose(new[] { saved, Cfg.Mount.DriveLetter }.Where(x => x is not null).Select(x => x!).Concat(Cfg.Mount.FallbackLetters), DriveLetters.InUse())
                 ?? throw new InvalidOperationException("No free drive letter.");
        // Right after a first install WinFsp's driver and launcher service can still be starting, so a failed mount is retried for a minute
        // before giving up (giving up at once left first-time users with no drive and no tray icon until they repaired the install).
        var status = -1;
        for (var attempt = 1; attempt <= 30; attempt++)
        {
            Host = new FileSystemHost(fs);
            status = Host.Mount(Letter, null, false, 0);
            if (status >= 0) break;
            Say($"Mount failed (0x{status:X8}); WinFsp may still be starting. Try {attempt} of 30.");
            try { Host.Dispose(); } catch { }
            await Task.Delay(2000);
        }
        if (status < 0) { Say($"Mount failed: 0x{status:X8}"); return 1; }
        SetSetting(Db, "mount_letter", Letter);
        try { ShellIntegration.SetDriveLabel(CloudVaultFileSystem.ShareHost, CloudVaultFileSystem.ShareName(Cfg.Mount.VolumeLabel), Cfg.Mount.VolumeLabel); } catch (Exception e) { Log.Warning(e, "could not set the drive's display name"); }
        Say($"MOUNTED {Letter}  ({accounts.Count} account(s), cache {Cfg.Cache.Directory})");

        // 7. IPC (spec 19)
        var service = new CoreService(this);
        Ipc = new IpcServer(IpcServer.CurrentUserPipeName(), service, ClientPolicy.For(AppContext.BaseDirectory, dev)) { Log = m => Log.Information(m) };
        Ipc.Start(); service.StartEvents();

        if (dev) { CloudVault.Core.Google.FaultInjector.Active = new CloudVault.Core.Google.FaultInjector(Path.Combine(DataDir, "fault.txt")); Log.Information("dev mode: fault injection enabled via {File}", Path.Combine(DataDir, "fault.txt")); }

        // 7a. Explorer right-click entries for this drive letter (removed again on exit)
        try { if (TrayLauncher.FindTrayExe() is { } trayExe) ShellIntegration.Register(Letter!, trayExe); } catch (Exception e) { Log.Warning(e, "could not register the Explorer menu entries"); }

        // 7a-2. make sure "start when I sign in" really exists (the installer's registration can fail silently)
        try { if (Cfg.Tray.StartAtLogon && !StartupRegistrar.IsRegistered()) { StartupRegistrar.Register(Environment.ProcessPath!); Log.Information("start at logon was missing and has been registered again"); } } catch (Exception e) { Log.Warning(e, "could not check or register start at logon"); }

        // 7b. tray (spec 21.1): started after the drive is up
        using var trayLauncher = new TrayLauncher(Log);
        if (!NoTray) trayLauncher.Start();

        // 8. per-account background work
        foreach (var rt in Runtimes.Values) StartAccountWork(rt, crawled: accounts.First(a => a.Id == rt.Id).Crawled);

        using var tick = new Timer(_ => { try { Writes.Tick(); } catch (Exception e) { Log.Error(e, "write tick failed"); } }, null, 1000, 1000);
        using var evictTimer = new Timer(_ => { try { Mgr.Evict((long)(Cfg.Cache.MaxSizeGb * 1e9), (long)(Cfg.Cache.MinFreeDiskGb * 1e9), Cfg.Cache.MaxAgeDays * 86400L); } catch (Exception e) { Log.Warning(e, "cache eviction failed"); } }, null, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5));
        var pinBusy = 0;
        using var pinTimer = new Timer(async _ =>
        {
            if (Interlocked.Exchange(ref pinBusy, 1) == 1) return;
            try { foreach (var rt in Runtimes.Values) { if (!rt.Health.ShouldAttemptNetwork()) continue; using var chk = Database.Open(DbPath); if (new SyncControl(chk).IsPaused(rt.Id)) continue; await Mgr.DownloadPinnedAsync(rt.Id, 20, default); } }
            catch (Exception e) { Log.Warning(e, "pinned download failed"); }
            finally { Interlocked.Exchange(ref pinBusy, 0); }
        }, null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));
        using var backupTimer = new Timer(_ => { try { lock (_dbLock) StartupRecovery.Backup(Db, Path.Combine(dataDir, "backup")); } catch (Exception e) { Log.Warning(e, "backup failed"); } }, null, TimeSpan.FromHours(6), TimeSpan.FromHours(6));

        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Stop.Set(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop.Set();
        Stop.Wait();

        // shutdown: stop new work, unmount, checkpoint (spec 6)
        Say("Shutting down...");
        // Safety net: an update or restart must never wait on a stuck shutdown. The database is crash-safe (WAL, unfinished work is re-queued at the next start),
        // so after 12 s the process is terminated outright (Environment.Exit can itself wait on the stuck native parts).
        new Thread(() => { Thread.Sleep(TimeSpan.FromSeconds(12)); try { Log.Warning("Shutdown took longer than 12 s; ending the process."); Serilog.Log.CloseAndFlush(); } catch { } System.Diagnostics.Process.GetCurrentProcess().Kill(); }) { IsBackground = true, Name = "shutdown-watchdog" }.Start();
        Ipc.Dispose();
        foreach (var rt in Runtimes.Values) rt.Stop();
        ShellIntegration.Unregister();
        Host.Unmount();
        foreach (var rt in Runtimes.Values) if (rt.Workers is not null) await rt.Workers.StopAsync();
        Writes.Dispose(); Mgr.Dispose();
        using (var cmd = Db.CreateCommand()) { cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)"; cmd.ExecuteNonQuery(); }
        return 0;
    }

    internal void ReloadAuth()
    {
        Auth = ClientSecretStore.Exists(DataDir) ? new AccountAuthenticator(ClientSecretStore.Load(DataDir)) : null;
        BuiltInAuth = BuiltInOAuthClient.TryLoad() is { } builtIn ? new AccountAuthenticator(builtIn) : null;
    }

    internal long AccountFree(string acct)
    {
        using var c2 = Database.Open(DbPath); using var cmd = c2.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(quota_limit-quota_usage,0) - COALESCE((SELECT SUM(COALESCE(bytes_total,0)-COALESCE(bytes_done,0)) FROM operations WHERE account_id=@a AND state IN ('PENDING','RUNNING','WAIT_RETRY','WAIT_BUDGET','BLOCKED')),0) FROM accounts WHERE account_id=@a";
        cmd.Parameters.AddWithValue("@a", acct); return Math.Max(0, Convert.ToInt64(cmd.ExecuteScalar() ?? 0));
    }

    /// <summary>Loads the stored sign-in and creates the account's runtime (no network). Returns false when the account needs a new sign-in.</summary>
    internal async Task<bool> PrepareAccountAsync(string id, string label, string? root, string state)
    {
        var auth = AuthFor(ClientKindOf(id));
        if (auth is null) { Log.Warning("account {Label}: the Google sign-in client it was added with is not available", label); Sync.SetState(id, "AUTH_REQUIRED", "no OAuth client"); return false; }
        var store = new DpapiDataStore(id, () => Blob(DbPath, id), b => SaveBlob(DbPath, id, b));
        var cred = await auth.LoadAsync(id, store, default);
        var saved0 = AccountStates.FromDb(state);
        var start = cred is null ? AccountState.AuthRequired
                  : saved0 is AccountState.Adding or AccountState.Crawling or AccountState.Offline or AccountState.Error ? AccountState.Active   // re-probe on start
                  : saved0;
        var health = new AccountHealth(start, () => DateTimeOffset.UtcNow);
        if (cred is null) { Log.Warning("account {Label}: no stored sign-in", label); Sync.SetState(id, "AUTH_REQUIRED", "no stored sign-in"); return false; }
        var gw = new DriveGateway(cred, new GatewayOptions(Cfg.Api.RequestsPerSecond, Cfg.Api.Burst, Cfg.Api.MetadataConcurrency, Cfg.Api.DownloadStreamsPerAccount, Cfg.Api.UploadConcurrency, Cfg.Api.MaxBackoffSeconds))
        { Log = m => Log.Debug("[{Account}] {Message}", label, m) };
        Runtimes[id] = new AccountRuntime(id, label, root ?? "", gw, health) { SavedAsProblem = saved0 is AccountState.Offline or AccountState.Error };
        return true;
    }

    /// <summary>Starts workers, quota timer and change poller for one account.</summary>
    internal void StartAccountWork(AccountRuntime rt, bool crawled)
    {
        var (id, label) = (rt.Id, rt.Label);
        var eo = new ExecutorOptions(Cfg.Upload.ChunkMb * 1024L * 1024, (long)(Cfg.Upload.DailyBudgetGb * UploadBudget.Gb), Cfg.Api.MaxBackoffSeconds, UpLimiter, Path.Combine(DataDir, "staging"));
        rt.Workers = new AccountWorkers(DbPath, id, rt.Gateway, eo, Cfg.Api.UploadConcurrency, 2) { Log = m => Log.Information("[{Account}] {Message}", label, m), Warn = (lvl, title, body) => Ipc?.Broadcast("Notification", new NotificationInfo(lvl, title, body, null)) };
        rt.Workers.Start();
        var quotaConn = Database.Open(DbPath); var quota = new QuotaService(quotaConn, id, rt.Gateway);
        rt.QuotaTimer = new Timer(async _ => { if (!rt.Health.ShouldAttemptNetwork()) return; try { await quota.RefreshAsync(default); OnRecovered(rt); } catch (Exception e) { OnFailure(rt, e); } }, null, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(Cfg.Sync.QuotaRefreshMinutes));

        if (rt.RootId == "" || !crawled) { Log.Warning("[{Account}] crawl not finished; not polling", label); return; }
        var pc = Database.Open(DbPath);
        var poller = new ChangePoller(pc, id, rt.RootId, rt.Gateway) { Log = m => Log.Information("[{Account}] {Message}", label, m), FoldersChanged = ids => NotifyFolders(Host, DbPath, id, ids) };
        rt.Poller = new PollScheduler(async ct =>
        {
            using var chk = Database.Open(DbPath);
            if (new SyncControl(chk).IsPaused(id) || !rt.Health.ShouldAttemptNetwork()) return;
            try
            {
                var res = await poller.PollOnceAsync(ct); OnRecovered(rt);
                if (res.Applied > 0 || res.Reconciled) Say($"  [{label}] poll applied {res.Applied} change(s){(res.Reconciled ? " (reconcile)" : "")}");
                if (res.Applied > 0) Ipc?.Broadcast("QueueChanged", id);
            }
            catch (Exception e) when (e is not OperationCanceledException) { OnFailure(rt, e); }
        }, TimeSpan.FromSeconds(Cfg.Sync.PollSeconds)) { Log = m => Log.Warning("[{Account}] {Message}", label, m) };
        rt.Workers.OpFinished = () => { rt.Poller!.SoonAfterOwnOp(TimeSpan.FromSeconds(Cfg.Sync.PollAfterOwnOpSeconds)); Ipc?.Broadcast("QueueChanged", id); };
        rt.Poller.Start();
    }

    /// <summary>A call worked: an account that was Offline or in Problem is Active again, and that is saved and shown (it used to stay "Offline" on screen).</summary>
    internal void OnRecovered(AccountRuntime rt)
    {
        var before = rt.Health.State; var after = rt.Health.OnSuccess();
        if (after == before && !(rt.SavedAsProblem && after == AccountState.Active)) return;
        rt.SavedAsProblem = false;
        lock (_dbLock) Sync.SetState(rt.Id, AccountStates.ToDb(after), null);
        Log.Information("[{Account}] state {Before} -> {After}", rt.Label, before, after);
        Ipc?.Broadcast("AccountChanged", rt.Id); Ipc?.Broadcast("StatusChanged");
    }

    /// <summary>Maps a failure to the account's state (spec 8). One account's failure never touches another's.</summary>
    internal void OnFailure(AccountRuntime rt, Exception e)
    {
        var inner = e is AggregateException a ? a.InnerException ?? e : e;
        var before = rt.Health.State;
        var after = inner switch
        {
            DriveException { Status: 401 } or global::Google.Apis.Auth.OAuth2.Responses.TokenResponseException => rt.Health.OnAuthRejected(),
            _ when CloudVault.Core.Google.DriveFailure.IsTransient(inner) => rt.Health.OnNetworkFailure(),
            _ => rt.Health.OnUnexpectedFailure(),
        };
        Log.Warning("[{Account}] {Type}: {Message}", rt.Label, inner.GetType().Name, inner.Message);
        if (after != before)
        {
            lock (_dbLock) Sync.SetState(rt.Id, AccountStates.ToDb(after), inner.Message);
            Log.Information("[{Account}] state {Before} -> {After}", rt.Label, before, after);
            Ipc?.Broadcast("AccountChanged", rt.Id); Ipc?.Broadcast("StatusChanged");
            if (after == AccountState.AuthRequired) Ipc?.Broadcast("Notification", new NotificationInfo("warning", "Sign in again", $"{rt.Label} needs you to sign in again.", "accounts"));
        }
    }

    private static void NotifyFolders(FileSystemHost host, string dbPath, string accountId, IReadOnlyCollection<string> driveIds)
    {
        try
        {
            using var c = Database.Open(dbPath); var repo = new ItemRepository(c, accountId);
            var infos = driveIds.Select(d => repo.GetByDriveId(d)).Where(r => r is not null).Select(r => repo.PathOf(r!.ItemId))
                .Where(p => p is not null).Select(p => new NotifyInfo { FileName = p!, Action = NotifyAction.Modified, Filter = NotifyFilter.ChangeFileName | NotifyFilter.ChangeDirName }).ToArray();
            if (infos.Length == 0) return;
            host.NotifyBegin(500); host.Notify(infos); host.NotifyEnd();
        }
        catch (Exception) { /* cosmetic: Explorer refreshes on next navigation */ }
    }

    internal void NotifyRoot()
    {
        try { Host.NotifyBegin(500); Host.Notify([new NotifyInfo { FileName = "\\", Action = NotifyAction.Modified, Filter = NotifyFilter.ChangeDirName }]); Host.NotifyEnd(); }
        catch (Exception) { /* cosmetic */ }
    }

    private static string? Setting(SqliteConnection c, string key) { using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT value FROM settings WHERE key=@k"; cmd.Parameters.AddWithValue("@k", key); return cmd.ExecuteScalar() as string; }
    private static void SetSetting(SqliteConnection c, string key, string v) { using var cmd = c.CreateCommand(); cmd.CommandText = "INSERT INTO settings(key,value) VALUES(@k,@v) ON CONFLICT(key) DO UPDATE SET value=@v"; cmd.Parameters.AddWithValue("@k", key); cmd.Parameters.AddWithValue("@v", v); cmd.ExecuteNonQuery(); }
    internal static byte[]? Blob(string dbPath, string id) { using var c = Database.Open(dbPath); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT token_blob FROM accounts WHERE account_id=@a"; cmd.Parameters.AddWithValue("@a", id); return cmd.ExecuteScalar() as byte[]; }
    internal static void SaveBlob(string dbPath, string id, byte[]? b) { using var c = Database.Open(dbPath); using var cmd = c.CreateCommand(); cmd.CommandText = "UPDATE accounts SET token_blob=@b WHERE account_id=@a"; cmd.Parameters.AddWithValue("@b", (object?)b ?? DBNull.Value); cmd.Parameters.AddWithValue("@a", id); cmd.ExecuteNonQuery(); }
}
