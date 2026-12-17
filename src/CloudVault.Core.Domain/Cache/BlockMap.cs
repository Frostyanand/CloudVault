namespace CloudVault.Core.Domain.Cache;

/// <summary>Bitmap of present 1 MiB blocks; persisted as 512-byte chunks of 4096 blocks (spec 7, 13.1).</summary>
public sealed class BlockMap
{
    public const int BlockSize = 1024 * 1024;
    public const int BlocksPerChunk = 4096;
    public const int ChunkBytes = BlocksPerChunk / 8;

    private readonly Dictionary<int, byte[]> _chunks = new();
    public long TotalBlocks { get; }
    public long PresentCount { get; private set; }

    public BlockMap(long fileSize) => TotalBlocks = (fileSize + BlockSize - 1) / BlockSize;

    public static long BlockOf(long offset) => offset / BlockSize;

    public bool Has(long block)
    {
        Check(block);
        return _chunks.TryGetValue((int)(block / BlocksPerChunk), out var c) &&
               (c[(int)(block % BlocksPerChunk) >> 3] & (1 << (int)(block & 7))) != 0;
    }

    public void Set(long block)
    {
        Check(block);
        var no = (int)(block / BlocksPerChunk);
        if (!_chunks.TryGetValue(no, out var c)) _chunks[no] = c = new byte[ChunkBytes];
        var i = (int)(block % BlocksPerChunk) >> 3;
        var mask = (byte)(1 << (int)(block & 7));
        if ((c[i] & mask) != 0) return;
        c[i] |= mask;
        PresentCount++;
    }

    public bool IsRangePresent(long firstBlock, long lastBlock)
    {
        for (var b = firstBlock; b <= lastBlock; b++) if (!Has(b)) return false;
        return true;
    }

    public IEnumerable<long> Missing(long firstBlock, long lastBlock)
    {
        for (var b = firstBlock; b <= lastBlock; b++) if (!Has(b)) yield return b;
    }

    public bool IsComplete => PresentCount == TotalBlocks;

    public IReadOnlyDictionary<int, byte[]> ToChunks() =>
        _chunks.Where(kv => kv.Value.Any(x => x != 0)).ToDictionary(kv => kv.Key, kv => (byte[])kv.Value.Clone());

    public static BlockMap FromChunks(long fileSize, IEnumerable<(int ChunkNo, byte[] Bitmap)> chunks)
    {
        var m = new BlockMap(fileSize);
        foreach (var (no, bmp) in chunks)
        {
            if (bmp.Length != ChunkBytes) throw new ArgumentException("bad bitmap length");
            for (var bit = 0; bit < BlocksPerChunk; bit++)
            {
                var block = (long)no * BlocksPerChunk + bit;
                if (block >= m.TotalBlocks) break;
                if ((bmp[bit >> 3] & (1 << (bit & 7))) != 0) m.Set(block);
            }
        }
        return m;
    }

    private void Check(long block)
    {
        if (block < 0 || block >= TotalBlocks) throw new ArgumentOutOfRangeException(nameof(block));
    }
}
