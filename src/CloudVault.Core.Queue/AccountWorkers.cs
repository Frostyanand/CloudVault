using CloudVault.Core.Data;
using CloudVault.Core.Google;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core.Queue;

/// <summary>Per-account queue workers (spec 15.2): 2 metadata + 2 upload workers, each with its own connection.</summary>
public sealed class AccountWorkers(string dbPath, string accountId, IDriveGateway gateway, ExecutorOptions? options = null, int uploadWorkers = 2, int metadataWorkers = 2) : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _tasks = [];
    public string AccountId => accountId;
    public Action<string>? Log { get; set; }
    /// <summary>Raised after an op finishes so the poller can run 3 s later (spec 10.2).</summary>
    public Action? OpFinished { get; set; }
    /// <summary>Notices the user should see (level, title, body).</summary>
    public Action<string, string, string>? Warn { get; set; }

    public void Start()
    {
        for (var i = 0; i < metadataWorkers; i++) _tasks.Add(Task.Run(() => Loop(true), _cts.Token));
        for (var i = 0; i < uploadWorkers; i++) _tasks.Add(Task.Run(() => Loop(false), _cts.Token));
    }

    private async Task Loop(bool metadata)
    {
        using var c = Database.Open(dbPath);
        var ops = new OperationRepository(c);
        var exec = new OperationExecutor(c, accountId, gateway, options) { Log = Log, Warn = Warn };
        var resolver = new DependencyResolver(c);
        var sync = new SyncControl(c);
        var idle = 0; var nextResolve = DateTime.MinValue;
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                // dependency resolving is bookkeeping, not latency-critical: every 5 s is plenty
                if (metadata && DateTime.UtcNow >= nextResolve)
                {
                    foreach (var n in resolver.Resolve(accountId)) Warn?.Invoke("warning", n.Title, n.Body);
                    nextResolve = DateTime.UtcNow.AddSeconds(5);
                }
                var paused = sync.IsPaused(accountId) || sync.NeedsSignIn(accountId);
                var op = ops.Claim(accountId, DateTimeOffset.UtcNow, paused, metadata);
                // poll quickly while work is flowing, back off to 1.5 s once the queue has been empty for a while (idle CPU)
                if (op is null) { idle++; await Task.Delay(idle < 20 ? 500 : 1500, _cts.Token).ConfigureAwait(false); continue; }
                idle = 0;
                await exec.RunAsync(op, _cts.Token).ConfigureAwait(false);
                try { ops.WriteHistory(op.OpId); } catch (SqliteException) { }
                OpFinished?.Invoke();
            }
            catch (OperationCanceledException) { break; }
            catch (SqliteException e) { Log?.Invoke("queue db error: " + e.Message); await Task.Delay(1000).ConfigureAwait(false); }
            catch (Exception e) { Log?.Invoke($"queue worker error (continuing): {e.GetType().Name}: {e.Message}"); await Task.Delay(1000).ConfigureAwait(false); }
        }
    }

    public async Task StopAsync()
    {
        _cts.Cancel();
        try { await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); } catch { }
    }

    public void Dispose() { _cts.Cancel(); }
}
