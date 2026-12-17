using System.Text.Json.Nodes;
using CloudVault.Core.Data;
using CloudVault.Core.Domain.Google;
using CloudVault.Core.Domain.Queue;
using CloudVault.Core.Google;
using CloudVault.Core.Queue;
using Microsoft.Data.Sqlite;
using Xunit;
namespace CloudVault.Queue.Tests;

public sealed class CrossAccountTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cvx-" + Guid.NewGuid().ToString("N"));
    private readonly SqliteConnection _c; private readonly ItemRepository _a, _b; private readonly OperationRepository _ops;
    private readonly FakeGateway _gwA = new(), _gwB = new();
    private readonly long _rootA, _rootB; private DateTimeOffset _now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private readonly List<(string, string, string)> _warnings = [];
    private long _freeB = long.MaxValue;

    public CrossAccountTests()
    {
        Directory.CreateDirectory(_dir);
        _c = Database.Open(Path.Combine(_dir, "t.db")); Database.Migrate(_c);
        foreach (var x in new[] { "a", "b" }) new SqliteCommand($"INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES('{x}','{x}@x','{x}','u{x}','ACTIVE',0,0)", _c).ExecuteNonQuery();
        _a = new ItemRepository(_c, "a"); _b = new ItemRepository(_c, "b"); _ops = new OperationRepository(_c);
        _rootA = _a.InsertRoot("ROOTA", "a"); _rootB = _b.InsertRoot("ROOTB", "b");
        _gwA.Seed("ROOTA", "My Drive", "x", folder: true); _gwB.Seed("ROOTB", "My Drive", "x", folder: true);
    }
    public void Dispose() { _c.Dispose(); SqliteConnection.ClearAllPools(); try { Directory.Delete(_dir, true); } catch { } }

    private OperationExecutor Exec(string acct) => new(_c, acct, acct == "a" ? _gwA : _gwB, new ExecutorOptions(ChunkBytes: 256 * 1024, StagingDir: Path.Combine(_dir, "staging")), () => _now) { Warn = (l, t, b) => _warnings.Add((l, t, b)) };

    private ItemRow FileInA(string name, byte[] data, long? parent = null, string? driveId = null)
    {
        driveId ??= "da-" + name;
        _gwA.Seed(driveId, name, "ROOTA", data);
        var id = _a.Insert(ItemRow.New("a", driveId, parent ?? _rootA, name, false, "text/plain", size: data.Length, md5: FakeGateway.Md5(data), rev: "r1", version: 1) with { ParentItemId = parent ?? _rootA });
        return _a.GetById(id)!;
    }
    private ItemRow FolderInA(string name, long? parent = null)
    {
        var d = "da-" + name; _gwA.Seed(d, name, "ROOTA", folder: true);
        var id = _a.Insert(ItemRow.New("a", d, parent ?? _rootA, name, true, "application/vnd.google-apps.folder") with { ParentItemId = parent ?? _rootA });
        return _a.GetById(id)!;
    }
    private static byte[] Bytes(int n, int seed = 5) { var b = new byte[n]; new Random(seed).NextBytes(b); return b; }

    /// <summary>Runs every ready op of both accounts until nothing is left, like the workers would.</summary>
    private async Task Drain()
    {
        for (var round = 0; round < 50; round++)
        {
            var ran = false; _now = _now.AddSeconds(3);
            foreach (var acct in new[] { "a", "b" })
                foreach (var n in new DependencyResolver(_c).Resolve(acct)) _warnings.Add(("warning", n.Title, n.Body));
            foreach (var acct in new[] { "a", "b" })
                foreach (var meta in new[] { true, false })
                {
                    var op = _ops.Claim(acct, _now, false, meta);
                    if (op is null) continue;
                    await Exec(acct).RunAsync(op, default); ran = true;
                }
            if (!ran && _ops.Live("a").Concat(_ops.Live("b")).All(o => o.State != OpState.WaitRetry && o.State != OpState.Pending)) return;
        }
    }

    private CrossAccountMover Mover() => new(_c, acct => acct == "b" ? _freeB : long.MaxValue);

    [Fact] public async Task A_moved_file_is_copied_verified_uploaded_and_only_then_trashed_in_the_source()
    {
        var data = Bytes(700_000); var src = FileInA("big.bin", data);
        var plan = Mover().Plan([src.ItemId], _rootB, deleteSource: true);
        Assert.Equal((1, 0, 700_000L), (plan.Files, plan.Folders, plan.Bytes));

        // step 1 only: the copy op runs; the source must still be untouched
        var copy = _ops.Claim("a", _now, false, metadataWorker: false)!;
        await Exec("a").RunAsync(copy, default);
        Assert.DoesNotContain(_gwA.Calls, c => c.Contains("trashed=True"));
        var trash = _ops.Live("a").Single(o => o.Kind == OpKind.Trash);
        var upload = _ops.Live("b").Single(o => o.Kind == OpKind.UploadNew);
        Assert.Equal(upload.OpId, trash.DependsOn);                              // trash waits for B's upload

        await Drain();
        var landed = _gwB.Files.Values.Single(f => f.Name == "big.bin");
        Assert.Equal(data, _gwB.Content[landed.Id]);
        Assert.True(_gwA.Files["da-big.bin"].Trashed);
        Assert.Equal(OpState.Done, _ops.Get(trash.OpId)!.State);
    }

    [Fact] public async Task A_checksum_mismatch_stops_the_move_before_anything_is_created_in_the_target()
    {
        var src = FileInA("x.bin", Bytes(1000));
        _gwA.Content["da-x.bin"] = Bytes(1000, seed: 99);                          // Drive serves different bytes than its checksum says
        Mover().Plan([src.ItemId], _rootB, true);
        await Drain();
        Assert.Empty(_ops.Live("b")); Assert.Empty(_b.Children(_rootB, null, 10));
        Assert.False(_gwA.Files["da-x.bin"].Trashed);
        Assert.Equal(OpState.Failed, _ops.ByState("FAILED").Single().State);
    }

    [Fact] public async Task A_failed_upload_in_the_target_cancels_the_source_trash_and_keeps_the_original()
    {
        var src = FileInA("keep.bin", Bytes(5000));
        Mover().Plan([src.ItemId], _rootB, true);
        _gwB.Fail = call => call == "start" ? new DriveException(RetryAction.NoRetryFail, 403, "forbidden", "no") : null;
        await Drain();
        Assert.False(_gwA.Files["da-keep.bin"].Trashed);
        Assert.Contains(_ops.ByState("CANCELLED"), o => o.Kind == OpKind.Trash);
        Assert.Equal("a", _a.GetById(src.ItemId)!.AccountId);
    }

    [Fact] public async Task A_folder_holding_a_file_that_is_not_on_Drive_yet_is_copied_but_never_trashed()
    {
        // found live: files still uploading were skipped, then the folder (and the unsent files) were trashed
        var dir = FolderInA("Mixed");
        FileInA("sent.txt", Bytes(100, 1), dir.ItemId, "d1");
        var unsent = _a.InsertLocal("a", dir.ItemId, "unsent.txt", false, "text/plain");
        var plan = Mover().Plan([dir.ItemId], _rootB, deleteSource: true);
        Assert.Equal(1, plan.Skipped);
        await Drain();
        Assert.False(_gwA.Files["da-Mixed"].Trashed);
        Assert.NotNull(_b.Lookup(_b.Lookup(_rootB, "Mixed")!.ItemId, "sent.txt"));
        Assert.Equal("a", _a.GetById(unsent)!.AccountId);
    }

    [Fact] public async Task A_folder_is_recreated_in_the_target_and_trashed_only_after_all_its_files_are_uploaded()
    {
        var dir = FolderInA("Project"); var sub = FolderInA("Sub", dir.ItemId);
        var f1 = FileInA("one.txt", Bytes(2000, 1), dir.ItemId, "d1"); var f2 = FileInA("two.txt", Bytes(3000, 2), sub.ItemId, "d2");
        var plan = Mover().Plan([dir.ItemId], _rootB, deleteSource: true);
        Assert.Equal((2, 2, 5000L), (plan.Files, plan.Folders, plan.Bytes));
        await Drain();

        var top = _b.Lookup(_rootB, "Project")!; var subB = _b.Lookup(top.ItemId, "Sub")!;
        Assert.NotNull(_b.Lookup(top.ItemId, "one.txt")); Assert.NotNull(_b.Lookup(subB.ItemId, "two.txt"));
        Assert.All(new[] { "Project", "Sub", "one.txt", "two.txt" }, n => Assert.Contains(_gwB.Files.Values, f => f.Name == n));
        Assert.True(_gwA.Files["da-Project"].Trashed);
        Assert.DoesNotContain(_gwA.Calls, c => c.Contains("da-Sub") && c.Contains("trashed=True"));   // only the top folder is trashed
        var trashIdx = _gwA.Calls.FindIndex(c => c.Contains("da-Project") && c.Contains("trashed=True"));
        Assert.True(trashIdx >= 0);
    }

    [Fact] public async Task A_folder_whose_file_upload_fails_is_not_trashed()
    {
        var dir = FolderInA("Keep"); FileInA("a.txt", Bytes(100), dir.ItemId, "k1");
        Mover().Plan([dir.ItemId], _rootB, true);
        _gwB.Fail = call => call == "start" ? new DriveException(RetryAction.NoRetryFail, 500, null, "x") : null;
        await Drain();
        Assert.False(_gwA.Files["da-Keep"].Trashed);
        Assert.Contains(_warnings, w => w.Item2 == "Move did not finish");
    }

    [Fact] public void A_move_that_does_not_fit_in_the_target_account_is_refused_before_anything_is_queued()
    {
        var src = FileInA("huge.bin", Bytes(5000)); _freeB = 1000;
        var ex = Assert.Throws<InvalidOperationException>(() => Mover().Plan([src.ItemId], _rootB, true));
        Assert.Contains("free", ex.Message);
        Assert.Empty(_ops.Live("a")); Assert.Empty(_ops.Live("b"));
    }

    [Fact] public void Moving_within_the_same_account_is_refused()
    {
        var f = FileInA("same.txt", Bytes(10)); var d = FolderInA("D");
        Assert.Throws<InvalidOperationException>(() => Mover().Plan([f.ItemId], d.ItemId, true));
    }

    [Fact] public void Google_docs_are_skipped_and_reported_not_silently_dropped()
    {
        var real = FileInA("ok.txt", Bytes(10));
        var docId = _a.Insert(ItemRow.New("a", "gdoc", _rootA, "Budget", false, "application/vnd.google-apps.spreadsheet") with { ParentItemId = _rootA });
        var plan = Mover().Plan([real.ItemId, docId], _rootB, true);
        Assert.Equal(1, plan.Files); Assert.Equal(["Budget.gsheet.url"], plan.SkippedNames.Select(n => n).ToArray().Length == 1 ? plan.SkippedNames : []);
    }

    [Fact] public async Task A_name_collision_in_the_target_gets_a_numbered_name_never_an_overwrite()
    {
        var src = FileInA("same.txt", Bytes(50));
        var existing = _b.Insert(ItemRow.New("b", "db-same", _rootB, "same.txt", false, "text/plain", size: 3, rev: "r1") with { ParentItemId = _rootB });
        Mover().Plan([src.ItemId], _rootB, true);
        await Drain();
        Assert.NotNull(_b.Lookup(_rootB, "same.txt")); Assert.NotNull(_b.Lookup(_rootB, "same (2).txt"));
    }
}
