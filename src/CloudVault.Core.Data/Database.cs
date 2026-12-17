using System.Reflection;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core.Data;

/// <summary>Opens connections with the spec 7 pragmas and applies numbered migrations (PRAGMA user_version).</summary>
public static class Database
{
    public static SqliteConnection Open(string path)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        var c = new SqliteConnection(cs);
        try
        {
            c.Open();
            Exec(c, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-65536;");
            return c;
        }
        catch { c.Dispose(); throw; }          // a corrupt file must not leave a handle open (recovery needs to move it)
    }

    public static int Migrate(SqliteConnection c)
    {
        var asm = Assembly.GetExecutingAssembly();
        var scripts = asm.GetManifestResourceNames()
            .Where(n => n.Contains(".Migrations.") && n.EndsWith(".sql"))
            .Select(n => (Name: n, No: int.Parse(n[(n.LastIndexOf(".Migrations.") + 12)..][..4])))
            .OrderBy(s => s.No).ToList();
        var current = Scalar(c, "PRAGMA user_version");
        foreach (var s in scripts.Where(s => s.No > current))
        {
            using var tx = c.BeginTransaction();
            using var r = new StreamReader(asm.GetManifestResourceStream(s.Name)!);
            using (var cmd = c.CreateCommand()) { cmd.Transaction = tx; cmd.CommandText = r.ReadToEnd(); cmd.ExecuteNonQuery(); }
            using (var cmd = c.CreateCommand()) { cmd.Transaction = tx; cmd.CommandText = $"PRAGMA user_version={s.No}"; cmd.ExecuteNonQuery(); }
            tx.Commit();
        }
        return Scalar(c, "PRAGMA user_version");
    }

    /// <summary>Spec startup step 3. True when the database is healthy.</summary>
    public static bool QuickCheckOk(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check";
        return (string?)cmd.ExecuteScalar() == "ok";
    }

    private static int Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }
}
