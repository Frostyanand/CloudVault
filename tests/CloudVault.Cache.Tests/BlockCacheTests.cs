using CloudVault.Core.Cache;
using CloudVault.Core.Domain.Cache;
using Xunit;
namespace CloudVault.Cache.Tests;

public sealed class Source(byte[] data) : IRangeSource
{
    public List<(long Off, long? Len)> Requests = [];
    public Func<Task>? Gate;
    public bool Fail;
    public async Task<Stream> OpenRangeAsync(string id, long offset, long? length, CancellationToken ct)
    {
        lock (Requests) Requests.Add((offset, length));
        if (Gate is not null) await Gate();
        if (Fail) throw new IOException("boom");
        var n = (int)Math.Min(length ?? data.Length, data.Length - offset);
        return new MemoryStream(data, (int)offset, n, false);
    }
}

public sealed class BlockCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cvc-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static byte[] Data(int n) { var d = new byte[n]; new Random(7).NextBytes(d); return d; }
    private BlockCacheFile Open(byte[] data, Source s, int chunkMb = 4, int smallMb = 0) =>
        new(Path.Combine(_dir, "a.bin"), "id", data.Length, s, new BlockCacheOptions { InitialChunkMb = chunkMb, SmallFileMb = smallMb });

    [Fact] public async Task Reads_correct_bytes_and_only_fetches_missing_blocks()
    {
        var data = Data(20 * 1024 * 1024); var s = new Source(data); using var f = Open(data, s, chunkMb: 4);
        var buf = new byte[1000];
        Assert.Equal(1000, await f.ReadAsync(10 * 1024 * 1024 + 5, buf, default));
        Assert.Equal(data.AsSpan(10 * 1024 * 1024 + 5, 1000).ToArray(), buf);
        Assert.True(f.Map.Has(10)); Assert.False(f.Map.Has(0));
        var before = s.Requests.Count;
        await f.ReadAsync(10 * 1024 * 1024 + 100, buf, default);
        Assert.Equal(before, s.Requests.Count);                      // served from cache
    }

    [Fact] public async Task Sparse_file_uses_far_less_disk_than_its_logical_size()
    {
        var data = Data(64 * 1024 * 1024); var s = new Source(data); using var f = Open(data, s, chunkMb: 1);
        await f.ReadAsync(0, new byte[4096], default);
        Assert.Equal(64 * 1024 * 1024, new FileInfo(f.Path).Length);
        Assert.True(SparseFile.PhysicalSize(f.Path) < 8 * 1024 * 1024, $"physical {SparseFile.PhysicalSize(f.Path)}");
    }

    [Fact] public async Task Concurrent_reads_of_the_same_block_trigger_one_request()
    {
        var data = Data(8 * 1024 * 1024); var tcs = new TaskCompletionSource();
        var s = new Source(data) { Gate = () => tcs.Task }; using var f = Open(data, s, chunkMb: 1);
        var reads = Enumerable.Range(0, 10).Select(_ => f.ReadAsync(2 * 1024 * 1024, new byte[100], default)).ToArray();
        await Task.Delay(100); tcs.SetResult();
        await Task.WhenAll(reads);
        Assert.Single(s.Requests);
    }

    [Fact] public async Task Failed_fetch_sets_no_bits_and_a_later_read_succeeds()
    {
        var data = Data(4 * 1024 * 1024); var s = new Source(data) { Fail = true }; using var f = Open(data, s, chunkMb: 1);
        await Assert.ThrowsAsync<IOException>(() => f.ReadAsync(0, new byte[10], default));
        Assert.Equal(0, f.Map.PresentCount);
        s.Fail = false;
        var buf = new byte[10]; await f.ReadAsync(0, buf, default);
        Assert.Equal(data.AsSpan(0, 10).ToArray(), buf);
    }

    [Fact] public async Task Small_file_is_fetched_whole_in_one_request()
    {
        var data = Data(3 * 1024 * 1024 + 123); var s = new Source(data); using var f = Open(data, s, chunkMb: 1, smallMb: 8);
        await f.ReadAsync(3 * 1024 * 1024, new byte[50], default);
        Assert.Single(s.Requests); Assert.True(f.Map.IsComplete);
    }

    [Fact] public async Task Read_past_eof_is_clamped_and_last_partial_block_works()
    {
        var data = Data(1024 * 1024 + 10); var s = new Source(data); using var f = Open(data, s);
        var buf = new byte[100];
        Assert.Equal(10, await f.ReadAsync(1024 * 1024, buf, default));
        Assert.Equal(0, await f.ReadAsync(data.Length, buf, default));
    }

    [Fact] public async Task Read_spanning_blocks_returns_contiguous_data()
    {
        var data = Data(6 * 1024 * 1024); var s = new Source(data); using var f = Open(data, s, chunkMb: 1);
        var buf = new byte[3 * 1024 * 1024];
        Assert.Equal(buf.Length, await f.ReadAsync(1024 * 1024 - 50, buf, default));
        Assert.Equal(data.AsSpan(1024 * 1024 - 50, buf.Length).ToArray(), buf);
    }
}

public sealed class BlockCacheAdvancedTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cvc2-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }
    private static byte[] Data(int n) { var d = new byte[n]; new Random(3).NextBytes(d); return d; }
    private BlockCacheFile Open(byte[] d, Source s, BlockCacheOptions o, string? md5 = null, BlockMap? existing = null) =>
        new(Path.Combine(_dir, "a.bin"), "id", d.Length, s, o, existing) { ExpectedMd5 = md5 };

    [Fact] public async Task A_large_read_is_split_into_chunks_fetched_in_parallel()
    {
        var data = Data(32 * 1024 * 1024); var inFlight = 0; var peak = 0;
        var s = new Source(data) { Gate = async () => { var n = Interlocked.Increment(ref inFlight); lock (data) peak = Math.Max(peak, n); await Task.Delay(150); Interlocked.Decrement(ref inFlight); } };
        using var f = Open(data, s, new BlockCacheOptions { InitialChunkMb = 4, MaxChunkMb = 4, SmallFileMb = 0, StreamsPerFile = 4 });
        var buf = new byte[32 * 1024 * 1024];
        Assert.Equal(buf.Length, await f.ReadAsync(0, buf, default));
        Assert.Equal(data, buf);
        Assert.Equal(8, s.Requests.Count); Assert.InRange(peak, 2, 4);     // 8 chunks of 4 MiB, at most 4 streams
    }

    [Fact] public async Task Sequential_reads_grow_the_chunk_and_a_seek_resets_it()
    {
        var data = Data(64 * 1024 * 1024); var s = new Source(data);
        using var f = Open(data, s, new BlockCacheOptions { InitialChunkMb = 2, MaxChunkMb = 16, SmallFileMb = 0 });
        var buf = new byte[1024 * 1024]; long off = 0;
        for (var i = 0; i < 6; i++) { await f.ReadAsync(off, buf, default); off += buf.Length; }
        var lens = s.Requests.Select(r => r.Len!.Value / (1024 * 1024)).ToList();
        Assert.True(lens.Max() > 2, string.Join(",", lens));              // grew past the initial 2 MiB
        s.Requests.Clear();
        await f.ReadAsync(50L * 1024 * 1024, buf, default);               // seek
        Assert.Equal(2, s.Requests.Single().Len!.Value / (1024 * 1024));
    }

    [Fact] public async Task Read_ahead_prefetches_after_a_sequential_read()
    {
        var data = Data(40 * 1024 * 1024); var s = new Source(data);
        using var f = Open(data, s, new BlockCacheOptions { InitialChunkMb = 1, MaxChunkMb = 8, SmallFileMb = 0, ReadAheadMb = 8 });
        var buf = new byte[1024 * 1024];
        await f.ReadAsync(0, buf, default); await f.ReadAsync(buf.Length, buf, default);   // second read is sequential
        for (var i = 0; i < 100 && !f.Map.Has(8); i++) await Task.Delay(50);
        Assert.True(f.Map.Has(8), "block 8 should have been prefetched");
    }

    [Fact] public async Task Completed_file_is_verified_against_md5_and_reports_a_match()
    {
        var data = Data(3 * 1024 * 1024); var s = new Source(data); var done = new TaskCompletionSource<bool>();
        using var f = Open(data, s, new BlockCacheOptions { SmallFileMb = 8 }, Convert.ToHexString(System.Security.Cryptography.MD5.HashData(data)).ToLowerInvariant());
        f.Completed = (_, ok) => done.TrySetResult(ok);
        await f.ReadAsync(0, new byte[10], default);
        Assert.True(await done.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact] public async Task A_wrong_md5_is_reported_as_a_mismatch()
    {
        var data = Data(3 * 1024 * 1024); var s = new Source(data); var done = new TaskCompletionSource<bool>();
        using var f = Open(data, s, new BlockCacheOptions { SmallFileMb = 8 }, new string('0', 32));
        f.Completed = (_, ok) => done.TrySetResult(ok);
        await f.ReadAsync(0, new byte[10], default);
        Assert.False(await done.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact] public async Task Progress_is_reported_and_an_existing_map_avoids_refetching_after_restart()
    {
        var data = Data(8 * 1024 * 1024); var s = new Source(data); BlockMap? saved = null;
        using (var f = Open(data, s, new BlockCacheOptions { InitialChunkMb = 4, SmallFileMb = 0 }))
        {
            f.Progress = file => saved = BlockMap.FromChunks(data.Length, file.Map.ToChunks().Select(kv => (kv.Key, kv.Value)));
            await f.ReadAsync(0, new byte[10], default);
            for (var i = 0; i < 50 && saved is null; i++) await Task.Delay(20);
        }
        Assert.NotNull(saved); s.Requests.Clear();
        using var again = Open(data, s, new BlockCacheOptions { InitialChunkMb = 4, SmallFileMb = 0 }, existing: saved);
        var buf = new byte[10]; await again.ReadAsync(0, buf, default);
        Assert.Empty(s.Requests); Assert.Equal(data.AsSpan(0, 10).ToArray(), buf);   // came from the surviving file
    }
}

public sealed class BlockCacheLimiterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cvc3-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact] public async Task Download_limit_slows_reads_to_roughly_the_configured_rate()
    {
        var data = new byte[3 * 1024 * 1024]; new Random(1).NextBytes(data);
        var opt = new BlockCacheOptions { SmallFileMb = 8, Limiter = new BandwidthLimiter(() => 2 * 1024 * 1024) };   // 2 MiB/s
        using var f = new BlockCacheFile(Path.Combine(_dir, "l.bin"), "id", data.Length, new Source(data), opt);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await f.ReadAsync(0, new byte[10], default);
        Assert.InRange(sw.Elapsed.TotalSeconds, 0.7, 4.0);                // 3 MiB at 2 MiB/s is about 1.5 s
    }
}
