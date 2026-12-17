using CloudVault.Contracts;
using CloudVault.Core.Ipc;

namespace CloudVault.Tray.Services;

public sealed class CoreUnavailableException(string m) : Exception(m);

/// <summary>Keeps one pipe connection to Core alive (spec 20.1: reconnects automatically) and relays Core's notifications.</summary>
public sealed class CoreConnection : ICoreEvents, IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private IpcClient? _client;
    public bool IsConnected => _client is { IsConnected: true };

    public event Action? Connected, Disconnected, StatusChanged, ConflictDetected;
    public event Action<string>? AccountChanged, QueueChanged;
    public event Action<long, long, long, double>? TransferProgress;
    public event Action<NotificationInfo>? NotificationReceived;

    public void Start() => _ = Task.Run(LoopAsync);

    /// <summary>A listener that throws must never end the reconnect loop: without it the tray would say "not running" for good.</summary>
    private static void Safe(Action? handlers)
    {
        if (handlers is null) return;
        foreach (var h in handlers.GetInvocationList().Cast<Action>()) { try { h(); } catch (Exception e) { App.LogCrash(e); } }
    }

    private async Task LoopAsync()
    {
        var pipe = IpcServer.CurrentUserPipeName();
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var c = await IpcClient.ConnectAsync(pipe, this, 1500, _cts.Token).ConfigureAwait(false);
                _client = c; Safe(Connected);
                try { await c.Completion.ConfigureAwait(false); } catch { }
            }
            catch (OperationCanceledException) { return; }
            catch { /* Core not running yet */ }
            finally { if (_client is not null) { _client.Dispose(); _client = null; Safe(Disconnected); } }
            try { await Task.Delay(2000, _cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Runs a Core call with the spec's 30 s limit; failures surface as <see cref="CoreUnavailableException"/> or the server's message.</summary>
    public async Task<T> QueryAsync<T>(Func<ICoreApi, Task<T>> call, TimeSpan? timeout = null)
    {
        var c = _client ?? throw new CoreUnavailableException("CloudVault is not running.");
        try { return await call(c.Api).WaitAsync(timeout ?? TimeSpan.FromSeconds(30)).ConfigureAwait(false); }
        catch (TimeoutException) { throw new CoreUnavailableException("CloudVault did not answer in time."); }
        catch (StreamJsonRpc.ConnectionLostException) { throw new CoreUnavailableException("The connection to CloudVault was lost."); }
        catch (StreamJsonRpc.RemoteInvocationException e) { throw new InvalidOperationException(e.Message, e); }
    }

    public Task CallAsync(Func<ICoreApi, Task> call, TimeSpan? timeout = null) => QueryAsync<bool>(async a => { await call(a).ConfigureAwait(false); return true; }, timeout);

    // ICoreEvents (invoked by StreamJsonRpc on a background thread)
    void ICoreEvents.StatusChanged() => StatusChanged?.Invoke();
    void ICoreEvents.AccountChanged(string accountId) => AccountChanged?.Invoke(accountId);
    void ICoreEvents.TransferProgress(long opId, long done, long total, double rate) => TransferProgress?.Invoke(opId, done, total, rate);
    void ICoreEvents.QueueChanged(string accountId) => QueueChanged?.Invoke(accountId);
    void ICoreEvents.ConflictDetected() => ConflictDetected?.Invoke();
    void ICoreEvents.Notification(NotificationInfo info) => NotificationReceived?.Invoke(info);

    public void Dispose() { _cts.Cancel(); _client?.Dispose(); }
}
