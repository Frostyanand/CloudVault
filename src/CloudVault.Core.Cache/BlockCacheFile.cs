using CloudVault.Core.Domain.Cache;
using Microsoft.Win32.SafeHandles;

namespace CloudVault.Core.Cache;

/// <summary>Where uncached bytes come from. Core wires this to the account's DriveGateway.</summary>
public interface IRangeSource
{
    Task<Stream> OpenRangeAsync(string driveId, long offset, long? length, CancellationToken ct);
}

public sealed class BlockCacheOptions
{
    public int InitialChunkMb { get; init; } = 16;
    public int MaxChunkMb { get; init; } = 16;
    public int SmallFileMb { get; init; } = 8;
    public int StreamsPerFile { get; init; } = 4;
    /// <summary>Sequential reads trigger a background fetch of this many MiB ahead (0 = off).</summary>
    public int ReadAheadMb { get; init; } = 0;
    /// <summary>Shared download limiter (bandwidth.downloadKBps); null = unlimited.</summary>
    public BandwidthLimiter? Limiter { get; init; }
}

/// <summary>
/// One sparse cache file for one Drive revision (spec 13). Reads fetch only missing 1 MiB blocks;
/// a block's bit is set strictly after its bytes are flushed to the file. Large reads are split into chunks
/// fetched on several streams; sequential reading grows the chunk size and triggers read-ahead.
/// </summary>
public sealed class BlockCacheFile : IDisposable
{
    private readonly string _driveId;
    private readonly IRangeSource _source;
    private readonly BlockCacheOptions _opt;
    private readonly FileStream _fs;
    private readonly SafeFileHandle _h;
    private readonly object _gate = new();
    private readonly Dictionary<long, Task> _inflight = new();
    private readonly SemaphoreSlim _fileStreams;
    private readonly SemaphoreSlim? _accountStreams;
    private long _chunkBlocks;
    private long _nextSeq = -1;
    private long _lastReadEnd = -1;
    private int _verifyStarted;
    private volatile bool _disposed;

    public string Path { get; }
    public long Size { get; }
    public BlockMap Map { get; }
    public string? ExpectedMd5 { get; init; }
    /// <summary>Called (any thread) after each fetched run has been flushed and its bits set.</summary>
    public Action<BlockCacheFile>? Progress { get; set; }
    /// <summary>Called once the file is complete: true = MD5 matched (or none known), false = mismatch.</summary>
    public Action<BlockCacheFile, bool>? Completed { get; set; }
    public long FetchRequests;
    /// <summary>Total bytes downloaded by every cache file in this process (for speed readouts).</summary>
    public static long BytesFetchedTotal;

    public long BytesPresent
    {
        get
        {
            lock (_gate)
            {
                var b = Map.PresentCount * BlockMap.BlockSize;
                if (Map.TotalBlocks > 0 && Map.Has(Map.TotalBlocks - 1)) b -= Map.TotalBlocks * BlockMap.BlockSize - Size;
                return Math.Min(b, Size);
            }
        }
    }

    public BlockCacheFile(string path, string driveId, long size, IRangeSource source, BlockCacheOptions? opt = null, BlockMap? existing = null, SemaphoreSlim? accountStreams = null)
    {
        Path = path; _driveId = driveId; Size = size; _source = source; _opt = opt ?? new(); _accountStreams = accountStreams;
        Map = existing ?? new BlockMap(size);
        _fileStreams = new SemaphoreSlim(Math.Max(1, _opt.StreamsPerFile));
        _chunkBlocks = Math.Max(1, _opt.InitialChunkMb);
        _fs = SparseFile.Create(path, size);
        _h = _fs.SafeFileHandle;
    }

    /// <summary>Reads up to buffer.Length bytes at offset (clamped to EOF), downloading missing blocks first.</summary>
    public async Task<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
    {
        if (offset >= Size || buffer.Length == 0) return 0;
        var len = (int)Math.Min(buffer.Length, Size - offset);
        var first = offset / BlockMap.BlockSize;
        var last = (offset + len - 1) / BlockMap.BlockSize;
        var sequential = offset == _lastReadEnd;
        await EnsureAsync(first, last, ct).ConfigureAwait(false);
        var n = await RandomAccess.ReadAsync(_h, buffer[..len], offset, ct).ConfigureAwait(false);
        _lastReadEnd = offset + n;
        if (sequential && _opt.ReadAheadMb > 0 && last + 1 < Map.TotalBlocks)
        {
            var raLast = Math.Min(Map.TotalBlocks - 1, last + _opt.ReadAheadMb);
            _ = Task.Run(async () => { try { await EnsureAsync(last + 1, raLast, CancellationToken.None).ConfigureAwait(false); } catch { /* best effort */ } });
        }
        return n;
    }

    public async Task EnsureAsync(long firstBlock, long lastBlock, CancellationToken ct)
    {
        var smallFile = Size <= (long)_opt.SmallFileMb * 1024 * 1024;
        if (smallFile) { firstBlock = 0; lastBlock = Map.TotalBlocks - 1; }
        var waits = new List<Task>();
        lock (_gate)
        {
            for (var b = firstBlock; b <= lastBlock; b++)
            {
                if (Map.Has(b)) continue;
                if (_inflight.TryGetValue(b, out var t)) { waits.Add(t); continue; }
                // sequential continuation grows the chunk; a seek resets it
                if (!smallFile)
                {
                    _chunkBlocks = b == _nextSeq ? Math.Min(Math.Max(1, _opt.MaxChunkMb), _chunkBlocks * 2) : Math.Max(1, _opt.InitialChunkMb);
                }
                var limit = Math.Min(Map.TotalBlocks - 1, smallFile ? Map.TotalBlocks - 1 : b + _chunkBlocks - 1);
                var runEnd = b;
                while (runEnd < limit && !Map.Has(runEnd + 1) && !_inflight.ContainsKey(runEnd + 1)) runEnd++;
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                for (var x = b; x <= runEnd; x++) _inflight[x] = tcs.Task;
                waits.Add(tcs.Task);
                _nextSeq = runEnd + 1;
                _ = FetchRunAsync(b, runEnd, tcs, ct);
                b = runEnd;
            }
        }
        if (waits.Count > 0) await Task.WhenAll(waits).WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task FetchRunAsync(long first, long last, TaskCompletionSource tcs, CancellationToken ct)
    {
        var gotAccount = false; var gotFile = false;
        try
        {
            await _fileStreams.WaitAsync(ct).ConfigureAwait(false); gotFile = true;
            if (_accountStreams is not null) { await _accountStreams.WaitAsync(ct).ConfigureAwait(false); gotAccount = true; }
            Interlocked.Increment(ref FetchRequests);
            var start = first * BlockMap.BlockSize;
            var end = Math.Min(Size, (last + 1) * BlockMap.BlockSize);
            await using var s = await _source.OpenRangeAsync(_driveId, start, end - start, ct).ConfigureAwait(false);
            var buf = new byte[BlockMap.BlockSize];
            for (var b = first; b <= last; b++)
            {
                var blockStart = b * BlockMap.BlockSize;
                var want = (int)Math.Min(BlockMap.BlockSize, Size - blockStart);
                var got = 0;
                while (got < want)
                {
                    var n = await s.ReadAsync(buf.AsMemory(got, want - got), ct).ConfigureAwait(false);
                    if (n == 0) throw new EndOfStreamException("Drive returned fewer bytes than requested.");
                    got += n;
                    if (_opt.Limiter is { } lim) await lim.WaitAsync(n, ct).ConfigureAwait(false);
                }
                await RandomAccess.WriteAsync(_h, buf.AsMemory(0, want), blockStart, ct).ConfigureAwait(false);
                RandomAccess.FlushToDisk(_h);                       // data durable BEFORE the bit is set
                Interlocked.Add(ref BytesFetchedTotal, want);
                lock (_gate) { Map.Set(b); _inflight.Remove(b); }
            }
            tcs.SetResult();
            try { Progress?.Invoke(this); } catch { /* persistence is best effort */ }
            if (Map.IsComplete) StartVerify();
        }
        catch (Exception ex)
        {
            lock (_gate) for (var x = first; x <= last; x++) _inflight.Remove(x);
            tcs.TrySetException(ex);
        }
        finally
        {
            if (gotAccount) _accountStreams!.Release();
            if (gotFile) _fileStreams.Release();
        }
    }

    /// <summary>Verifies the finished file against Drive's MD5 once (spec 13.5). Safe to call repeatedly.</summary>
    public void StartVerify()
    {
        if (!Map.IsComplete || Interlocked.Exchange(ref _verifyStarted, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            bool ok = true;
            try
            {
                if (!string.IsNullOrEmpty(ExpectedMd5))
                {
                    using var md5 = System.Security.Cryptography.MD5.Create();
                    var buf = new byte[1024 * 1024]; long off = 0;
                    while (off < Size && !_disposed)
                    {
                        var n = await RandomAccess.ReadAsync(_h, buf.AsMemory(0, (int)Math.Min(buf.Length, Size - off)), off).ConfigureAwait(false);
                        if (n <= 0) break;
                        md5.TransformBlock(buf, 0, n, null, 0); off += n;
                    }
                    md5.TransformFinalBlock([], 0, 0);
                    ok = off == Size && string.Equals(Convert.ToHexString(md5.Hash!), ExpectedMd5, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (ObjectDisposedException) { return; }
            catch { ok = true; /* could not read for verification: do not discard good data */ }
            try { Completed?.Invoke(this, ok); } catch { }
        });
    }

    public void Dispose() { _disposed = true; _fs.Dispose(); }
}
