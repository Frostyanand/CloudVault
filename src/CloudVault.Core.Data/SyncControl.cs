using Microsoft.Data.Sqlite;
namespace CloudVault.Core.Data;

/// <summary>Global and per-account pause/resume (spec 6 SyncController). State lives in the database so every worker sees it.</summary>
public sealed class SyncControl(SqliteConnection c)
{
    private long Scalar(string sql, params (string, object)[] ps)
    { using var cmd = c.CreateCommand(); cmd.CommandText = sql; foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v); return Convert.ToInt64(cmd.ExecuteScalar() ?? 0); }
    private void Exec(string sql, params (string, object)[] ps)
    { using var cmd = c.CreateCommand(); cmd.CommandText = sql; foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v); cmd.ExecuteNonQuery(); }

    public bool GlobalPaused => Scalar("SELECT count(*) FROM settings WHERE key='global_paused' AND value='1'") > 0;
    public void SetGlobalPaused(bool paused) => Exec("INSERT INTO settings(key,value) VALUES('global_paused',@v) ON CONFLICT(key) DO UPDATE SET value=@v", ("@v", paused ? "1" : "0"));
    public bool AccountPausedFlag(string accountId) => Scalar("SELECT paused FROM accounts WHERE account_id=@a", ("@a", accountId)) != 0;
    public void SetAccountPaused(string accountId, bool paused) => Exec("UPDATE accounts SET paused=@p WHERE account_id=@a", ("@p", paused ? 1 : 0), ("@a", accountId));
    /// <summary>Effective pause: global OR the account's own flag.</summary>
    public bool IsPaused(string accountId) => GlobalPaused || AccountPausedFlag(accountId);
    /// <summary>True while the account needs the user to sign in again: queued work waits, nothing is failed or dropped.</summary>
    public bool NeedsSignIn(string accountId) => Scalar("SELECT count(*) FROM accounts WHERE account_id=@a AND state='AUTH_REQUIRED'", ("@a", accountId)) > 0;

    public void SetState(string accountId, string state, string? error = null) =>
        Exec("UPDATE accounts SET state=@s,last_error=@e,updated_at=@t WHERE account_id=@a", ("@s", state), ("@e", (object?)error ?? DBNull.Value), ("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds()), ("@a", accountId));
}
