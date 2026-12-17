using CloudVault.Core.Data;
using CloudVault.Core.Google;
using CloudVault.Core.Google.Auth;

namespace CloudVault.Core;

/// <summary>Developer tool: makes a change on Drive from a SECOND client (as if from the web) so change tracking can be tested.</summary>
public static class PokeCommand
{
    public static async Task<int> RunAsync(string clientJson, string[] a)
    {
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudVault");
        var db = Path.Combine(data, "cloudvault.db");
        using var c = Database.Open(db);
        string id, root;
        using (var cmd = c.CreateCommand()) { cmd.CommandText = "SELECT account_id,root_file_id FROM accounts LIMIT 1"; using var r = cmd.ExecuteReader(); r.Read(); id = r.GetString(0); root = r.GetString(1); }
        var auth = new AccountAuthenticator(AccountAuthenticator.ParseClientJson(File.ReadAllText(clientJson)));
        var store = new DpapiDataStore(id, () => { using var c2 = Database.Open(db); using var cmd = c2.CreateCommand(); cmd.CommandText = "SELECT token_blob FROM accounts WHERE account_id=@a"; cmd.Parameters.AddWithValue("@a", id); return cmd.ExecuteScalar() as byte[]; },
            b => { using var c2 = Database.Open(db); using var cmd = c2.CreateCommand(); cmd.CommandText = "UPDATE accounts SET token_blob=@b WHERE account_id=@a"; cmd.Parameters.AddWithValue("@b", (object?)b ?? DBNull.Value); cmd.Parameters.AddWithValue("@a", id); cmd.ExecuteNonQuery(); });
        var cred = await auth.LoadAsync(id, store, default) ?? throw new InvalidOperationException("not signed in");
        using var gw = new DriveGateway(cred);
        switch (a[0])
        {
            case "create-folder": { var f = await gw.CreateFolderAsync(a.Length > 2 ? a[2] : root, a[1], Guid.NewGuid().ToString(), default); Console.WriteLine("created " + f.Id); break; }
            case "find": { var l = await gw.ListChildrenAsync(root, null, default); foreach (var f in l.Files) Console.WriteLine($"{f.Id} {f.Name}"); break; }
            case "rename": await gw.UpdateMetadataAsync(a[1], new MetadataPatch(Name: a[2]), default); Console.WriteLine("renamed"); break;
            case "trash": await gw.UpdateMetadataAsync(a[1], new MetadataPatch(Trashed: true), default); Console.WriteLine("trashed"); break;
        }
        return 0;
    }
}
