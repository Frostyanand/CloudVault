using System.IO.Pipes;
using CloudVault.Contracts;
using StreamJsonRpc;

namespace CloudVault.Core.Ipc;

/// <summary>Connects to Core's pipe and exposes <see cref="ICoreApi"/>; server notifications are forwarded to <see cref="ICoreEvents"/>.</summary>
public sealed class IpcClient : IDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private JsonRpc? _rpc;
    public ICoreApi Api { get; private set; } = null!;
    public Task Completion => _rpc?.Completion ?? Task.CompletedTask;
    public bool IsConnected => _rpc is { IsDisposed: false } && _pipe.IsConnected;

    private IpcClient(NamedPipeClientStream pipe) { _pipe = pipe; }

    public static async Task<IpcClient> ConnectAsync(string pipeName, ICoreEvents? events, int timeoutMs = 2000, CancellationToken ct = default)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false); }
        catch { pipe.Dispose(); throw; }
        var c = new IpcClient(pipe);
        c._rpc = new JsonRpc(new HeaderDelimitedMessageHandler(pipe, new SystemTextJsonFormatter()));
        if (events is not null) c._rpc.AddLocalRpcTarget(events, new JsonRpcTargetOptions { AllowNonPublicInvocation = false });
        c.Api = c._rpc.Attach<ICoreApi>();
        c._rpc.StartListening();
        // the server drops unauthorised clients right after accept: probe so callers learn that now, not on their first real call
        try { await c.Api.GetStatusAsync().WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
        catch { c.Dispose(); throw; }
        return c;
    }

    public void Dispose() { _rpc?.Dispose(); _pipe.Dispose(); }
}
