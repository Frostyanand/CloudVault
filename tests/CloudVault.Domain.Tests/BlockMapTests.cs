using CloudVault.Core.Domain.Cache;
using Xunit;
namespace CloudVault.Domain.Tests;

public class BlockMapTests
{
    private const long GiB4 = 4L * 1024 * 1024 * 1024;

    [Fact]
    public void Set_and_test_across_chunk_boundary()
    {
        var m = new BlockMap(GiB4 + 10L * BlockMap.BlockSize);
        foreach (var b in new long[] { 0, 4095, 4096, 4097 }) m.Set(b);
        Assert.True(m.Has(4095)); Assert.True(m.Has(4096)); Assert.False(m.Has(4098));
        Assert.Equal(4, m.PresentCount);
        m.Set(4095);
        Assert.Equal(4, m.PresentCount);
    }

    [Fact]
    public void Ranges_and_missing()
    {
        var m = new BlockMap(10L * BlockMap.BlockSize);
        m.Set(2); m.Set(3);
        Assert.True(m.IsRangePresent(2, 3));
        Assert.Equal(new long[] { 4, 5 }, m.Missing(3, 5).Where(b => b > 3));
        Assert.False(m.IsComplete);
    }

    [Fact]
    public void Persistence_round_trip()
    {
        var size = GiB4 + 5L * BlockMap.BlockSize;
        var m = new BlockMap(size);
        foreach (var b in new long[] { 1, 4095, 4096, 4100 }) m.Set(b);
        var m2 = BlockMap.FromChunks(size, m.ToChunks().Select(kv => (kv.Key, kv.Value)));
        Assert.Equal(m.PresentCount, m2.PresentCount);
        foreach (var b in new long[] { 1, 4095, 4096, 4100 }) Assert.True(m2.Has(b));
        Assert.False(m2.Has(2));
    }

    [Fact]
    public void Complete_when_all_set_and_partial_last_block_counts()
    {
        var m = new BlockMap(BlockMap.BlockSize + 1);
        Assert.Equal(2, m.TotalBlocks);
        m.Set(0); m.Set(1);
        Assert.True(m.IsComplete);
        Assert.Throws<ArgumentOutOfRangeException>(() => m.Set(2));
    }
}
