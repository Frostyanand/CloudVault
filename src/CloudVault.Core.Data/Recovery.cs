using System.Text.Json.Nodes;
using CloudVault.Core.Domain.Queue;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core.Data;

public sealed record RecoveryReport(int OpsReset, int UploadsRequeued, int OrphanStagingFiles, int LostLocalCopies, int StaleLocalRows, int StaleCacheRows, int FinishedStagingRemoved = 0);

public sealed record OpenResult(SqliteConnection Connection, bool Restored, bool StartedEmpty, string? CorruptCopy);

/// <summary>Startup steps 3-4 (spec 6) and crash recovery (spec 15.5).</summary>
public static class StartupRecovery
{
    /// <summary>Open, migrate, quick_check. On corruption: keep the bad file as .corrupt-ts, restore the newest backup or start empty.</summary>
    public static OpenResult OpenDatabase(string dbPath, string backupDir)
    {
        SqliteConnection? c = null;
        try
        {
            if (File.Exists(dbPath))
            {
                c = Database.Open(dbPath); Database.Migrate(c);
                if (Database.QuickCheckOk(c)) return new OpenResult(c, false, false, null);
                c.Dispose(); c = null;
            }
            else { c = Database.Open(dbPath); Database.Migrate(c); return new OpenResult(c, false, false, null); }
        }
        catch (SqliteException) { c?.Dispose(); c = null; }
        SqliteConnection.ClearAllPools();

        var corrupt = $"{dbPath}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}";
        File.Move(dbPath, corrupt, overwrite: true);
        foreach (var ext in new[] { "-wal", "-shm" }) if (File.Exists(dbPath + ext)) File.Move(dbPath + ext, corrupt + ext, overwrite: true);

        foreach (var b in (Directory.Exists(backupDir) ? Directory.GetFiles(backupDir, "cloudvault-*.db") : []).OrderByDescending(f => f))
        {
            try
            {
                File.Copy(b, dbPath, overwrite: true);
                var r = Database.Open(dbPath); Database.Migrate(r);
                if (Database.QuickCheckOk(r)) return new OpenResult(r, true, false, corrupt);
                r.Dispose(); SqliteConnection.ClearAllPools(); File.Delete(dbPath);
            }
            catch (SqliteException) { SqliteConnection.ClearAllPools(); if (File.Exists(dbPath)) File.Delete(dbPath); }
        }
        var empty = Database.Open(dbPath); Database.Migrate(empty);
        return new OpenResult(empty, false, true, corrupt);
    }

    /// <summary>VACUUM INTO a timestamped backup; keep the newest <paramref name="keep"/> (spec 7).</summary>
    public static string Backup(SqliteConnection c, string backupDir, int keep = 3)
    {
        Directory.CreateDirectory(backupDir);
        var path = Path.Combine(backupDir, $"cloudvault-{DateTime.UtcNow:yyyyMMddHHmmssfff}.db");
        using (var cmd = c.CreateCommand()) { cmd.CommandText = $"VACUUM INTO '{path.Replace("'", "''")}'"; cmd.ExecuteNonQuery(); }
        foreach (var old in Directory.GetFiles(backupDir, "cloudvault-*.db").OrderByDescending(f => f).Skip(keep)) File.Delete(old);
        return path;
    }

    /// <summary>Runs before the drive is mounted.</summary>
    public static RecoveryReport Recover(SqliteConnection c, string stagingDir, string? cacheDir = null)
    {
        var ops = new OperationRepository(c);
        var reset = ops.RecoverRunning();
        Directory.CreateDirectory(stagingDir);

        // rows -> files
        var rows = new List<(long ItemId, string Path, bool Dirty, string? BaseRev)>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT item_id,path,dirty,base_revision_id FROM local_files";
            using var r = cmd.ExecuteReader(); while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1), r.GetInt64(2) != 0, r.IsDBNull(3) ? null : r.GetString(3)));
        }
        int lost = 0, stale = 0, requeued = 0, finished = 0;
        var items = new ItemRepository(c, "");
        foreach (var (itemId, path, dirty, baseRev) in rows)
        {
            var item = items.GetById(itemId);
            if (!File.Exists(path))
            {
                if (dirty && item is not null)
                {
                    items.SetLocalState(itemId, "CONFLICT");
                    Exec(c, "INSERT INTO conflicts(item_id,reason,detected_at) VALUES(@i,'LOCAL_COPY_LOST',@t)", ("@i", itemId), ("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
                    Exec(c, "UPDATE local_files SET dirty=0 WHERE item_id=@i", ("@i", itemId));
                    lost++;
                }
                else { Exec(c, "DELETE FROM local_files WHERE item_id=@i", ("@i", itemId)); stale++; }
                continue;
            }
            // a finished upload whose staging copy was never removed (for example the program was ended while the cache was taking the file over):
            // Drive holds exactly these bytes (same revision, nothing written since, nothing queued), so the copy only wastes disk space
            if (!dirty && item is { DriveId: not null, HeadRevisionId: not null } fin && baseRev == fin.HeadRevisionId
                && new FileInfo(path).Length == fin.Size && ops.Live(fin.AccountId).All(o => o.ItemId != itemId))
            {
                try { File.Delete(path); Exec(c, "DELETE FROM local_files WHERE item_id=@i", ("@i", itemId)); finished++; continue; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (dirty && item is { Trashed: false } && !ops.HasLiveUpload(itemId, includeRunning: true))
            {
                var size = new FileInfo(path).Length;
                if (item.DriveId is null) ops.Enqueue(item.AccountId, OpKind.UploadNew, itemId, new JsonObject { ["itemId"] = itemId, ["size"] = size }, dependsOn: ops.LiveCreateOpFor(item.AccountId, item.ParentItemId ?? 0));
                else ops.Enqueue(item.AccountId, OpKind.UploadUpdate, itemId, new JsonObject { ["itemId"] = itemId, ["size"] = size, ["baseRevisionId"] = baseRev });
                requeued++;
            }
        }

        // files -> rows: unknown staging files are never deleted, they go to staging\recovered
        var known = rows.Select(r => Path.GetFullPath(r.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var recovered = Path.Combine(stagingDir, "recovered");
        var orphans = 0;
        foreach (var f in Directory.GetFiles(stagingDir))
        {
            if (known.Contains(Path.GetFullPath(f))) continue;
            Directory.CreateDirectory(recovered);
            File.Move(f, Path.Combine(recovered, $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Path.GetFileName(f)}"), overwrite: false);
            orphans++;
        }

        // cache rows whose file is gone
        int staleCache = 0;
        var cacheRows = new List<(long, string)>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT item_id,path FROM cache_files";
            using var r = cmd.ExecuteReader(); while (r.Read()) cacheRows.Add((r.GetInt64(0), r.GetString(1)));
        }
        foreach (var (id, p) in cacheRows) if (!File.Exists(p)) { Exec(c, "DELETE FROM cache_files WHERE item_id=@i", ("@i", id)); staleCache++; }

        return new RecoveryReport(reset, requeued, orphans, lost, stale, staleCache, finished);
    }

    private static void Exec(SqliteConnection c, string sql, params (string, object)[] ps)
    { using var cmd = c.CreateCommand(); cmd.CommandText = sql; foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v); cmd.ExecuteNonQuery(); }
}
