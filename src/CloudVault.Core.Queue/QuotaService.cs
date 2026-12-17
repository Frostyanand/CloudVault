using CloudVault.Core.Data;
using CloudVault.Core.Google;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core.Queue;

/// <summary>about.get every 10 minutes, after each GB uploaded and after big deletes (spec 10.4). Real numbers only.</summary>
public sealed class QuotaService(SqliteConnection c, string accountId, IDriveGateway gateway)
{
    private long _bytesSinceRefresh;
    public const long RefreshAfterBytes = 1_000_000_000;

    /// <summary>Call after an upload/delete; returns true when a refresh is due now.</summary>
    public bool NoteBytes(long bytes) => (_bytesSinceRefresh += Math.Abs(bytes)) >= RefreshAfterBytes;

    public async Task<AboutInfo> RefreshAsync(CancellationToken ct)
    {
        var a = await gateway.GetAboutAsync(ct).ConfigureAwait(false);
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "UPDATE accounts SET quota_limit=@l,quota_usage=@u,quota_drive=@d,quota_trash=@t,quota_updated_at=@n,updated_at=@n WHERE account_id=@a";
            cmd.Parameters.AddWithValue("@l", a.Limit); cmd.Parameters.AddWithValue("@u", a.Usage); cmd.Parameters.AddWithValue("@d", a.UsageInDrive); cmd.Parameters.AddWithValue("@t", a.UsageInDriveTrash);
            cmd.Parameters.AddWithValue("@n", DateTimeOffset.UtcNow.ToUnixTimeSeconds()); cmd.Parameters.AddWithValue("@a", accountId);
            cmd.ExecuteNonQuery();
        }
        if (a.Limit - a.Usage > 0) new OperationRepository(c).UnblockAccount(accountId);        // "account is full" ops resume when space appears
        _bytesSinceRefresh = 0;
        return a;
    }
}
