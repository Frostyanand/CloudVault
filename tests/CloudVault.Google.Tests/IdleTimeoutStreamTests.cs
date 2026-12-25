using CloudVault.Core.Google;
using Xunit;

namespace CloudVault.Google.Tests;

public class IdleTimeoutStreamTests
{
    private sealed class Silent : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) { await Task.Delay(Timeout.Infinite, ct); return 0; }
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override void Flush() { } public override long Seek(long o, SeekOrigin s) => 0; public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
    }

    [Fact] public async Task A_connection_that_goes_silent_fails_instead_of_hanging()
    {
        using var s = new IdleTimeoutStream(new Silent(), TimeSpan.FromMilliseconds(150));
        var t = s.ReadAsync(new byte[10]).AsTask();
        var done = await Task.WhenAny(t, Task.Delay(3000));
        Assert.Same(t, done);
        await Assert.ThrowsAsync<IOException>(() => t);
    }

    [Fact] public async Task Normal_data_passes_through()
    {
        using var s = new IdleTimeoutStream(new MemoryStream([1, 2, 3, 4]), TimeSpan.FromSeconds(5));
        var buf = new byte[4]; Assert.Equal(4, await s.ReadAsync(buf)); Assert.Equal(new byte[] { 1, 2, 3, 4 }, buf);
    }

    [Fact] public async Task The_callers_own_cancellation_is_not_reported_as_a_timeout()
    {
        using var s = new IdleTimeoutStream(new Silent(), TimeSpan.FromSeconds(30)); using var cts = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { _ = await s.ReadAsync(new byte[1], cts.Token); });
    }
}
