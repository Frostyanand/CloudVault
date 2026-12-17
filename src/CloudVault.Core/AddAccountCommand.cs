using CloudVault.Core.Data;
using CloudVault.Core.Google;
using CloudVault.Core.Google.Auth;
using CloudVault.Core.Index;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core;

/// <summary>Spec 8 "Adding an account", as a CLI command until the Tray flow exists.</summary>
public static class AddAccountCommand
{
    public static async Task<int> RunAsync(string clientJsonPath, string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var client = AccountAuthenticator.ParseClientJson(File.ReadAllText(clientJsonPath));
        using var db = Database.Open(Path.Combine(dataDir, "cloudvault.db"));
        Database.Migrate(db);

        var accountId = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Exec(db, "INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES(@a,@e,@e,'','ADDING',@t,@t)", ("@a", accountId), ("@e", "pending-" + accountId), ("@t", now));

        var store = new DpapiDataStore(accountId, () => Blob(db, accountId), b => SaveBlob(db, accountId, b));
        var auth = new AccountAuthenticator(client);
        Console.WriteLine("Opening your browser for Google sign-in (5 minute limit)...");
        global::Google.Apis.Auth.OAuth2.UserCredential cred;
        try { cred = await auth.AuthorizeAsync(accountId, store, null, CancellationToken.None); }
        catch (Exception ex) { Exec(db, "DELETE FROM accounts WHERE account_id=@a", ("@a", accountId)); Console.Error.WriteLine("Sign-in failed: " + SecretRedactor.Redact(ex.Message)); return 2; }

        using var gw = new DriveGateway(cred) { Log = m => Console.WriteLine("  [drive] " + SecretRedactor.Redact(m)) };
        var about = await gw.GetAboutAsync(default);
        if (Scalar(db, "SELECT count(*) FROM accounts WHERE google_user_id=@p", ("@p", about.PermissionId)) > 0)
        {
            Exec(db, "DELETE FROM accounts WHERE account_id=@a", ("@a", accountId));
            Console.Error.WriteLine("This Google account is already connected."); return 3;
        }
        var root = await gw.GetFileAsync("root", default);
        var label = about.Email.Split('@')[0];
        Exec(db, "UPDATE accounts SET email=@e,label=@l,google_user_id=@p,root_file_id=@r,state='CRAWLING',quota_limit=@ql,quota_usage=@qu,quota_drive=@qd,quota_trash=@qt,quota_updated_at=@t,updated_at=@t WHERE account_id=@a",
            ("@e", about.Email), ("@l", label), ("@p", about.PermissionId), ("@r", root.Id), ("@ql", about.Limit), ("@qu", about.Usage), ("@qd", about.UsageInDrive), ("@qt", about.UsageInDriveTrash), ("@t", now), ("@a", accountId));
        Console.WriteLine($"Connected: {about.Email} as folder '{label}'. Storage: {about.Usage / 1e9:0.0} GB used of {about.Limit / 1e9:0.0} GB (Drive {about.UsageInDrive / 1e9:0.0} GB, trash {about.UsageInDriveTrash / 1e9:0.0} GB).");

        var crawl = new SqliteCrawlStore(db, accountId, root.Id);
        var indexer = new Indexer(gw, crawl, root.Id);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await indexer.CrawlAsync(new Progress<CrawlProgress>(p => Console.WriteLine($"  crawl: {p.Items} items, {p.Pages} pages, {p.Elapsed.TotalSeconds:0}s")), CancellationToken.None);
        var repo = new ItemRepository(db, accountId);
        Console.WriteLine($"Crawl done in {sw.Elapsed.TotalSeconds:0.0}s. Indexed {repo.CountAll()} items (incl. root). Database: {Path.Combine(dataDir, "cloudvault.db")}");
        return 0;
    }

    private static byte[]? Blob(SqliteConnection c, string id)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT token_blob FROM accounts WHERE account_id=@a"; cmd.Parameters.AddWithValue("@a", id);
        return cmd.ExecuteScalar() as byte[];
    }
    private static void SaveBlob(SqliteConnection c, string id, byte[]? b) =>
        Exec(c, "UPDATE accounts SET token_blob=@b WHERE account_id=@a", ("@b", (object?)b ?? DBNull.Value), ("@a", id));
    private static void Exec(SqliteConnection c, string sql, params (string, object)[] ps)
    { using var cmd = c.CreateCommand(); cmd.CommandText = sql; foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v); cmd.ExecuteNonQuery(); }
    private static long Scalar(SqliteConnection c, string sql, params (string, object)[] ps)
    { using var cmd = c.CreateCommand(); cmd.CommandText = sql; foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v); return Convert.ToInt64(cmd.ExecuteScalar()); }
}
