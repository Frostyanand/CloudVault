using CloudVault.Core.Data;
using CloudVault.Core.Google;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core.Index;

public sealed record PollResult(int Applied, int Pages, bool Reconciled, IReadOnlyCollection<string> AffectedFolderDriveIds);

/// <summary>Spec 10.2: poll changes.list, apply each page and its token in ONE transaction, reconcile when the token is rejected.</summary>
public sealed class ChangePoller(SqliteConnection c, string accountId, string rootDriveId, IDriveGateway gateway)
{
    public Action<string>? Log { get; set; }
    /// <summary>Folders (drive ids) whose listing changed, after commit: used to refresh open Explorer windows.</summary>
    public Action<IReadOnlyCollection<string>>? FoldersChanged { get; set; }
    public Action<long, string>? ConflictDetected { get; set; }

    private string? Token()
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT page_token FROM accounts WHERE account_id=@a"; cmd.Parameters.AddWithValue("@a", accountId);
        return cmd.ExecuteScalar() as string;
    }

    private void SetToken(string token, SqliteTransaction tx)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "UPDATE accounts SET page_token=@t,updated_at=@n WHERE account_id=@a";
        cmd.Parameters.AddWithValue("@t", token); cmd.Parameters.AddWithValue("@a", accountId); cmd.Parameters.AddWithValue("@n", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.ExecuteNonQuery();
    }

    public async Task<PollResult> PollOnceAsync(CancellationToken ct)
    {
        var token = Token() ?? throw new InvalidOperationException("account has no page token (crawl not finished)");
        var store = new SqliteIndexStore(c, accountId, rootDriveId);
        var processor = new ChangeProcessor(store, gateway);
        var affected = new HashSet<string>();
        int applied = 0, pages = 0;

        while (true)
        {
            ChangePage page;
            try { page = await gateway.ListChangesAsync(token, ct).ConfigureAwait(false); }
            catch (DriveException e) when (e.Status is 400 or 404)
            {
                Log?.Invoke("page token rejected: running full reconcile");
                return await ReconcileAsync(ct).ConfigureAwait(false);
            }

            using (var tx = c.BeginTransaction())
            {
                var res = await processor.ApplyPageAsync(page, ct).ConfigureAwait(false);
                SetToken(page.NextPageToken ?? page.NewStartPageToken ?? token, tx);         // token only after its changes are applied, same commit
                tx.Commit();
                applied += res.Applied; pages++;
                foreach (var f in res.AffectedFolders) affected.Add(f);
                foreach (var (id, reason) in res.Conflicts) ConflictDetected?.Invoke(0, $"{reason}:{id}");
            }
            if (page.NextPageToken is null) break;
            token = page.NextPageToken;
        }
        if (affected.Count > 0) FoldersChanged?.Invoke(affected);
        return new PollResult(applied, pages, false, affected);
    }

    /// <summary>Spec 10.2: crawl again, diff against the index, apply differences. Local unsent changes are kept.</summary>
    public async Task<PollResult> ReconcileAsync(CancellationToken ct)
    {
        var newToken = await gateway.GetStartPageTokenAsync(ct).ConfigureAwait(false);      // before listing, as in the first crawl
        var all = new List<DriveFile>();
        string? next = null;
        do { var p = await gateway.ListAllFilesAsync(next, ct).ConfigureAwait(false); all.AddRange(p.Files); next = p.NextPageToken; } while (next is not null);
        var tree = TreeBuilder.Build(all, rootDriveId);

        var store = new SqliteIndexStore(c, accountId, rootDriveId);
        var processor = new ChangeProcessor(store, gateway);
        using var tx = c.BeginTransaction();
        var live = store.LiveDriveIds();
        var changes = new List<ChangeItem>();
        var now = DateTimeOffset.UtcNow;
        foreach (var f in tree)
        {
            live.Remove(f.Id);
            // present or not, hand it to the processor with an unbeatable version so differences are applied; echoes are cheap no-ops
            var existing = store.GetByDriveId(f.Id);
            if (existing is null || existing.Version != f.Version || existing.Name != f.Name || existing.HeadRevisionId != f.HeadRevisionId)
                changes.Add(new ChangeItem(f.Id, false, f with { Version = Math.Max(f.Version ?? 0, (existing?.Version ?? 0) + 1) }, now));
        }
        foreach (var gone in live)                                                          // in the index but no longer on Drive
        {
            if (store.GetByDriveId(gone) is { LocalState: "SYNCED" or "CONFLICT" }) changes.Add(new ChangeItem(gone, true, null, now));
        }
        var res = await processor.ApplyPageAsync(new ChangePage(changes, null, newToken), ct).ConfigureAwait(false);
        SetToken(newToken, tx);
        tx.Commit();
        if (res.AffectedFolders.Count > 0) FoldersChanged?.Invoke(res.AffectedFolders);
        return new PollResult(res.Applied, 1, true, res.AffectedFolders);
    }
}

/// <summary>Runs <see cref="ChangePoller"/> every 45 s, 3 s after our own ops, and on demand (spec 10.2).</summary>
public sealed class PollScheduler(Func<CancellationToken, Task> poll, TimeSpan interval) : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _kick = new(0);
    private Task? _task;
    public Action<string>? Log { get; set; }
    private volatile bool _paused;
    private DateTimeOffset _soon = DateTimeOffset.MaxValue;

    public void Start() => _task = Task.Run(Loop);
    public bool Paused { get => _paused; set => _paused = value; }
    public void SyncNow() { _soon = DateTimeOffset.UtcNow; _kick.Release(); }
    public void SoonAfterOwnOp(TimeSpan delay) { _soon = DateTimeOffset.UtcNow + delay; _kick.Release(); }

    private async Task Loop()
    {
        var next = DateTimeOffset.UtcNow;                             // first poll immediately
        while (!_cts.IsCancellationRequested)
        {
            var wait = (next < _soon ? next : _soon) - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero) { try { await _kick.WaitAsync(wait, _cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { break; } }
            var now = DateTimeOffset.UtcNow;
            if (now < next && now < _soon) continue;
            if (_paused) { next = now + interval; _soon = DateTimeOffset.MaxValue; continue; }
            try { await poll(_cts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { break; } catch (Exception e) { Log?.Invoke("poll failed: " + e.Message); }
            next = DateTimeOffset.UtcNow + interval; _soon = DateTimeOffset.MaxValue;
        }
    }

    public void Dispose() { _cts.Cancel(); }
}
