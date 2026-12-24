using System.Diagnostics;
using System.Text.Json.Nodes;
using CloudVault.Core.Data;
using CloudVault.Core.Domain.Queue;
using CloudVault.Core.Queue;
using Microsoft.Data.Sqlite;
using Xunit;
namespace CloudVault.Queue.Tests;

public sealed class ParallelUploadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cvp-" + Guid.NewGuid().ToString("N"));
    public ParallelUploadTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { SqliteConnection.ClearAllPools(); try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>Queues <paramref name="files"/> small uploads against a Drive that takes 100 ms per call and returns how long the workers need.</summary>
    private async Task<(TimeSpan Elapsed, int Done)> RunAsync(int uploadWorkers, int files)
    {
        var db = Path.Combine(_dir, $"t{uploadWorkers}.db"); var gw = new FakeGateway { LatencyMs = 100 }; gw.Seed("ROOT", "My Drive", "x", folder: true);
        using (var c = Database.Open(db))
        {
            Database.Migrate(c);
            new SqliteCommand("INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES('a','a@x','a','u','ACTIVE',0,0)", c).ExecuteNonQuery();
            var items = new ItemRepository(c, "a"); var ops = new OperationRepository(c); var root = items.InsertRoot("ROOT", "a");
            for (var i = 0; i < files; i++)
            {
                var id = items.InsertLocal("a", root, $"f{i}.txt", false, "text/plain");
                var path = Path.Combine(_dir, $"{uploadWorkers}-{i}.bin"); File.WriteAllBytes(path, new byte[1000]);
                new SqliteCommand($"INSERT INTO local_files(item_id,path,dirty,last_write) VALUES({id},'{path.Replace("'", "''")}',1,100)", c).ExecuteNonQuery();
                ops.Enqueue("a", OpKind.UploadNew, id, new JsonObject { ["itemId"] = id });
            }
        }
        using var w = new AccountWorkers(db, "a", gw, new ExecutorOptions(ChunkBytes: 256 * 1024), uploadWorkers, 1);
        var sw = Stopwatch.StartNew(); w.Start();
        int done;
        do
        {
            await Task.Delay(100);
            using var c = Database.Open(db);
            done = Convert.ToInt32(new SqliteCommand("SELECT count(*) FROM operations WHERE state='DONE'", c).ExecuteScalar());
        } while (done < files && sw.Elapsed < TimeSpan.FromSeconds(60));
        return (sw.Elapsed, done);
    }

    /// <summary>A big queue (a dataset of small files) must not starve the workers: all of them have to find work, not just two.</summary>
    [Fact] public async Task A_large_queue_keeps_all_twelve_upload_workers_busy()
    {
        var db = Path.Combine(_dir, "big.db"); var gw = new FakeGateway { LatencyMs = 100 }; gw.Seed("ROOT", "My Drive", "x", folder: true);
        using (var c = Database.Open(db))
        {
            Database.Migrate(c);
            new SqliteCommand("INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES('a','a@x','a','u','ACTIVE',0,0)", c).ExecuteNonQuery();
            var items = new ItemRepository(c, "a"); var ops = new OperationRepository(c); var root = items.InsertRoot("ROOT", "a");
            var file = Path.Combine(_dir, "shared.bin"); File.WriteAllBytes(file, new byte[1000]);
            for (var i = 0; i < 6000; i++)
            {
                var id = items.InsertLocal("a", root, $"f{i}.txt", false, "text/plain");
                new SqliteCommand($"INSERT INTO local_files(item_id,path,dirty,last_write) VALUES({id},'{file.Replace("'", "''")}',1,100)", c).ExecuteNonQuery();
                ops.Enqueue("a", OpKind.UploadNew, id, new JsonObject { ["itemId"] = id });
            }
        }
        using var w = new AccountWorkers(db, "a", gw, new ExecutorOptions(ChunkBytes: 256 * 1024), 12, 2);
        w.Start(); await Task.Delay(6000);
        int done, running;
        using (var c = Database.Open(db)) { done = Convert.ToInt32(new SqliteCommand("SELECT count(*) FROM operations WHERE state='DONE'", c).ExecuteScalar()); running = Convert.ToInt32(new SqliteCommand("SELECT count(*) FROM operations WHERE state='RUNNING'", c).ExecuteScalar()); }
        Assert.True(done >= 150 && running >= 8, $"done={done} running={running} after 6 s (12 workers, 0.2 s per file: about 300 expected)");
    }

    [Fact] public async Task Twelve_upload_workers_are_several_times_faster_than_two()
    {
        var two = await RunAsync(2, 48);
        var twelve = await RunAsync(12, 48);
        Assert.Equal(48, two.Done); Assert.Equal(48, twelve.Done);
        Assert.True(twelve.Elapsed.TotalSeconds * 3 < two.Elapsed.TotalSeconds, $"2 workers {two.Elapsed.TotalSeconds:0.0}s, 12 workers {twelve.Elapsed.TotalSeconds:0.0}s");
    }
}
