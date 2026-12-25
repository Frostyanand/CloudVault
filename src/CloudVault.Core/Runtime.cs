using System.Collections.Concurrent;
using CloudVault.Core.Cache;
using CloudVault.Core.Domain.Cache;
using CloudVault.Core.Data;
using CloudVault.Core.Domain.Google;
using CloudVault.Core.FileSystem;
using CloudVault.Core.Google;
using CloudVault.Core.Google.Auth;
using CloudVault.Core.Index;
using Fsp.Interop;
using CloudVault.Core.Queue;
using Fsp;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core;

sealed class GatewayRangeSource(DriveGateway gw) : IRangeSource
{
    public Task<Stream> OpenRangeAsync(string driveId, long offset, long? length, CancellationToken ct) => gw.OpenRangeAsync(driveId, offset, length, ct);
}

/// <summary>Maps items to cache files, persists their block maps, verifies, evicts and pins (spec 13, 17).</summary>
sealed class CacheManager : IFileDataProvider, IDisposable
{
    private volatile string _dir;
    private readonly Func<string, IRangeSource?> _sourceFor;
    private readonly BlockCacheOptions _opt;
    private readonly ConcurrentDictionary<(long, string?), Lazy<BlockCacheFile>> _files = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _accountStreams = new();
    private readonly ConcurrentDictionary<long, long> _lastTouch = new();
    private readonly SqliteConnection _db;
    private readonly CacheRepository _repo;
    private readonly object _dbGate = new();
    private readonly int _accountStreamLimit;
    public Action<string>? Log { get; set; }
    /// <summary>The configured cache size limit, read when needed because Settings can change it while running.</summary>
    public Func<long> MaxCacheBytes { get; set; } = () => long.MaxValue;
    /// <summary>Settings: whether a finished upload may stay in the cache (off: its staging copy is deleted at once).</summary>
    public Func<bool> KeepFinishedUploads { get; set; } = () => true;
    public const int OpenWindowSeconds = 60;

    public CacheManager(string cacheDir, Func<string, IRangeSource?> sourceFor, BlockCacheOptions opt, string dbPath, int accountStreamLimit = 8)
    {
        _dir = cacheDir; _sourceFor = sourceFor; _opt = opt; _accountStreamLimit = accountStreamLimit;
        _db = Database.Open(dbPath); _repo = new CacheRepository(_db);
        Directory.CreateDirectory(cacheDir);
    }

    public string CacheDirectory => _dir;
    /// <summary>Switch where NEW cache files go. Files already cached keep their recorded path until evicted (spec 13.1).</summary>
    public void SetDirectory(string dir) { System.IO.Directory.CreateDirectory(dir); _dir = dir; }
    private T Db<T>(Func<CacheRepository, T> f) { lock (_dbGate) return f(_repo); }
    private void Db(Action<CacheRepository> f) { lock (_dbGate) f(_repo); }

    public bool IsFullyCached(long itemId) => _files.Where(kv => kv.Key.Item1 == itemId).Any(kv => kv.Value.IsValueCreated && kv.Value.Value.Map.IsComplete)
        || Db(r => r.Get(itemId)) is { Complete: true, Verified: true };

    private string PathFor(ItemRow item) => Path.Combine(_dir, item.AccountId, $"{item.DriveId}.{item.HeadRevisionId}.bin");

    private BlockCacheFile Open(ItemRow item, IRangeSource src)
    {
        return _files.GetOrAdd((item.ItemId, item.HeadRevisionId), _ => new Lazy<BlockCacheFile>(() =>
        {
            var path = PathFor(item);
            var row = Db(r => r.Get(item.ItemId));
            BlockMap? map = null;
            if (row is not null && row.Revision == item.HeadRevisionId && row.Size == item.Size && File.Exists(row.Path))
            { path = row.Path; map = BlockMap.FromChunks(item.Size, Db(r => r.LoadBlocks(item.ItemId))); }
            else
            {
                if (row is not null && row.Path != path) TryDelete(row.Path);        // an older revision's file
                if (File.Exists(path)) TryDelete(path);                              // a file we have no record of
                Db(r => r.Upsert(item.ItemId, item.HeadRevisionId ?? "", path, item.Size));
            }
            var sem = _accountStreams.GetOrAdd(item.AccountId, _ => new SemaphoreSlim(_accountStreamLimit));
            var f = new BlockCacheFile(path, item.DriveId!, item.Size, src, _opt, map, sem) { ExpectedMd5 = item.Md5 };
            var itemId = item.ItemId;
            f.Progress = file => Persist(itemId, file, verified: false);
            f.Completed = (file, ok) => OnCompleted(itemId, item.HeadRevisionId, file, ok);
            if (map is { IsComplete: true } && row is { Verified: false }) f.StartVerify();
            return f;
        })).Value;
    }

    private void Persist(long itemId, BlockCacheFile f, bool verified)
    {
        Db(r =>
        {
            r.SaveBlocks(itemId, f.Map.ToChunks());
            r.UpdateProgress(itemId, f.BytesPresent, f.Map.IsComplete, verified);
        });
    }

    private void OnCompleted(long itemId, string? rev, BlockCacheFile f, bool ok)
    {
        if (ok) { Persist(itemId, f, verified: true); return; }
        // Drive's checksum disagrees with the downloaded bytes: throw the copy away and fetch again next time (spec 13.5)
        Log?.Invoke($"cache: MD5 mismatch for item {itemId}; discarding cached copy");
        Forget(itemId, rev, f);
    }

    private void Forget(long itemId, string? rev, BlockCacheFile? f)
    {
        if (_files.TryRemove((itemId, rev), out _)) f?.Dispose();
        var path = Db(r => r.Delete(itemId));
        if (path is not null) TryDelete(path);
    }

    private static bool TryDelete(string p) { try { File.Delete(p); return !File.Exists(p); } catch (IOException) { return false; } catch (UnauthorizedAccessException) { return false; } }

    public int Read(ItemRow item, long offset, Span<byte> buffer)
    {
        var src = _sourceFor(item.AccountId);
        var file = Open(item, src ?? NoSource.Instance);
        // cached bytes still read when the account is signed out / offline; uncached bytes fail via the source
        if (src is null && !file.Map.IsRangePresent(offset / BlockMap.BlockSize, Math.Min(file.Map.TotalBlocks - 1, (offset + Math.Max(1, buffer.Length) - 1) / BlockMap.BlockSize)))
            throw new FileDataException(FileSystemBase.STATUS_DEVICE_NOT_READY, "account not signed in");
        TouchMaybe(item.ItemId);
        var tmp = new byte[buffer.Length];
        try
        {
            var n = file.ReadAsync(offset, tmp, default).GetAwaiter().GetResult();
            tmp.AsSpan(0, n).CopyTo(buffer);
            return n;
        }
        catch (DriveException e) when (e.Action is RetryAction.NoRetryFail && e.Status == 401) { throw new FileDataException(FileSystemBase.STATUS_DEVICE_NOT_READY, "sign in again"); }
        catch (DriveException e) when (e.Action == RetryAction.NoRetryMarkReadOnly) { throw new FileDataException(FileSystemBase.STATUS_ACCESS_DENIED, e.Message); }
        catch (DriveException) { throw new FileDataException(FileSystemBase.STATUS_IO_DEVICE_ERROR, "drive error"); }
        catch (HttpRequestException) { throw new FileDataException(FileSystemBase.STATUS_DEVICE_NOT_READY, "offline"); }
    }

    private sealed class NoSource : IRangeSource
    {
        public static readonly NoSource Instance = new();
        public Task<Stream> OpenRangeAsync(string driveId, long offset, long? length, CancellationToken ct) => throw new HttpRequestException("account not signed in");
    }

    private void TouchMaybe(long itemId)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (_lastTouch.TryGetValue(itemId, out var t) && now - t < 10) return;
        _lastTouch[itemId] = now;
        Db(r => r.Touch(itemId));
    }

    /// <summary>The move guard (spec 16.2) only protects files that were fully read from the cache moments ago.</summary>
    public bool WasFullyReadRecently(long itemId, int seconds) =>
        Db(r => r.Get(itemId)) is { Complete: true } row && row.LastAccess > DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds;

    /// <summary>Take over a finished upload's staging file as a complete, verified cache file (spec 14.4).</summary>
    public bool AdoptUpload(ItemRow item, string stagingPath)
    {
        try
        {
            if (item.DriveId is null || string.IsNullOrEmpty(item.HeadRevisionId)) return false;
            if (!KeepFinishedUploads()) return false;
            var size = new System.IO.FileInfo(stagingPath).Length;
            if (size != item.Size) return false;
            var dest = PathFor(item);
            // a huge file would fill the cache by itself, and between drives "moving" it is a full copy done while writes wait: delete the staging copy instead
            var sameVolume = string.Equals(Path.GetPathRoot(Path.GetFullPath(stagingPath)), Path.GetPathRoot(Path.GetFullPath(dest)), StringComparison.OrdinalIgnoreCase);
            if (!CloudVault.Core.Domain.Cache.CachePolicy.ShouldAdoptUpload(size, MaxCacheBytes(), sameVolume)) return false;
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (_files.TryRemove((item.ItemId, item.HeadRevisionId), out var old) && old.IsValueCreated) old.Value.Dispose();
            var prev = Db(r => r.Get(item.ItemId));
            if (prev is not null && prev.Path != dest) TryDelete(prev.Path);
            if (File.Exists(dest)) File.Delete(dest);
            File.Move(stagingPath, dest);
            Db(r => r.AdoptComplete(item.ItemId, item.HeadRevisionId, dest, item.Size));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log?.Invoke("cache: could not adopt upload: " + e.Message);
            try { var d = PathFor(item); if (Db(r => r.Get(item.ItemId))?.Path != d && File.Exists(d)) File.Delete(d); } catch (Exception) { }   // a half-copied file must not stay behind
            return false;
        }
    }

    /// <summary>Evicts least-recently-used unpinned files until within limits (spec 17.3). Returns bytes freed.</summary>
    public long Evict(long maxBytes, long minFreeBytes, long maxAgeSeconds = 0)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var cands = Db(r => r.EvictionCandidates()).Select(c => c.LastAccess > now - OpenWindowSeconds ? c with { OpenHandles = c.OpenHandles + 1 } : c).ToList();
        long free;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_dir))!).AvailableFreeSpace; } catch { free = long.MaxValue; }
        var unpinned = cands.Where(c => !c.Pinned).Sum(c => c.Bytes);
        var plan = EvictionPlanner.Plan(cands, maxBytes, unpinned, free, minFreeBytes, maxAgeSeconds > 0 ? maxAgeSeconds : null, now);
        long freed = 0;
        foreach (var id in plan.Victims)
        {
            var key = _files.Keys.Where(k => k.Item1 == id).ToList();
            foreach (var k in key) if (_files.TryRemove(k, out var lz) && lz.IsValueCreated) lz.Value.Dispose();
            var row = Db(r => r.Get(id)); if (row is null) continue;
            var path = Db(r => r.Delete(id)); if (path is not null) TryDelete(path);
            freed += row.BytesPresent;
        }
        if (plan.Victims.Count > 0) Log?.Invoke($"cache: evicted {plan.Victims.Count} file(s), {freed / 1048576} MB; limits met: {plan.LimitsMet}");
        return freed;
    }

    /// <summary>Evict cache under these items now ("Free up space"): never pinned, dirty or just-read files.</summary>
    public long FreeUnder(IReadOnlyCollection<long> itemIds)
    {
        var set = itemIds.ToHashSet(); var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); long freed = 0;
        foreach (var c in Db(r => r.EvictionCandidates()).Where(c => set.Contains(c.ItemId) && !c.Pinned && !c.Dirty && c.OpenHandles == 0 && c.LastAccess <= now - OpenWindowSeconds))
        {
            foreach (var k in _files.Keys.Where(k => k.Item1 == c.ItemId).ToList()) if (_files.TryRemove(k, out var lz) && lz.IsValueCreated) lz.Value.Dispose();
            var path = Db(r => r.Delete(c.ItemId)); if (path is not null) TryDelete(path);
            freed += c.Bytes;
        }
        return freed;
    }

    /// <summary>Delete cache files that have no row (crashed downloads) and rows whose file is gone.</summary>
    public int CleanOrphans()
    {
        var known = Db(r => r.All());
        var paths = known.Select(k => k.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var n = 0;
        if (System.IO.Directory.Exists(_dir))
            foreach (var f in System.IO.Directory.EnumerateFiles(_dir, "*.bin", SearchOption.AllDirectories))
                if (!paths.Contains(f)) { if (TryDelete(f)) n++; else Log?.Invoke("cache: could not delete the unrecorded file " + Path.GetFileName(f)); }
        foreach (var k in known) if (!File.Exists(k.Path)) { Db(r => r.Delete(k.ItemId)); n++; }
        return n;
    }

    public (long Total, long Unpinned, long Pinned) Sizes() => Db(r => r.Sizes());

    /// <summary>Downloads pinned files that are not yet fully cached. Returns the number started.</summary>
    public async Task<int> DownloadPinnedAsync(string accountId, int batch, CancellationToken ct)
    {
        var src = _sourceFor(accountId); if (src is null) return 0;
        var items = Db(r => r.PinnedNeedingDownload(accountId, batch));
        var done = 0;
        foreach (var it in items)
        {
            ct.ThrowIfCancellationRequested();
            var f = Open(it, src);
            try { await f.EnsureAsync(0, f.Map.TotalBlocks - 1, ct).ConfigureAwait(false); done++; }
            catch (Exception e) when (e is HttpRequestException or DriveException or IOException) { Log?.Invoke("cache: pin download failed for " + it.DriveName + ": " + e.Message); break; }
        }
        return done;
    }

    public CacheRepository Repo => _repo;
    public T WithRepo<T>(Func<CacheRepository, T> f) => Db(f);

    public void Dispose()
    {
        foreach (var f in _files.Values) if (f.IsValueCreated) f.Value.Dispose();
        lock (_dbGate) _db.Dispose();
    }
}

sealed class QuotaSpace(string dbPath) : IVolumeSpace
{
    public (long, long) Get()
    {
        using var c = Database.Open(dbPath);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(SUM(quota_limit),0), COALESCE(SUM(MAX(0,quota_limit-quota_usage)),0) FROM accounts WHERE state NOT IN ('ADDING','DISCONNECTING')";
        using var r = cmd.ExecuteReader(); r.Read();
        return (r.GetInt64(0), r.GetInt64(1));
    }
}

/// <summary>Reads of uncached data fail at once (device not ready) when the account cannot reach Google (spec 13.4); cached blocks still read.</summary>
sealed class HealthGatedSource(IRangeSource inner, CloudVault.Core.Domain.Accounts.AccountHealth health) : IRangeSource
{
    public Task<Stream> OpenRangeAsync(string driveId, long offset, long? length, CancellationToken ct)
    {
        if (health.State is CloudVault.Core.Domain.Accounts.AccountState.AuthRequired or CloudVault.Core.Domain.Accounts.AccountState.Offline or CloudVault.Core.Domain.Accounts.AccountState.Disconnecting)
            throw new HttpRequestException("account not available: " + health.State);
        return inner.OpenRangeAsync(driveId, offset, length, ct);
    }
}
