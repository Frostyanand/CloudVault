using System.Text.Json.Nodes;
using CloudVault.Core.Data;
using CloudVault.Core.Domain.Queue;
using Microsoft.Data.Sqlite;
using Xunit;
namespace CloudVault.Data.Tests;

public sealed class OperationRepositoryTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"cv-{Guid.NewGuid():N}.db");
    private readonly SqliteConnection _c;
    private readonly OperationRepository _q;
    private readonly ItemRepository _items;
    private readonly long _root;
    public OperationRepositoryTests()
    {
        _c = Database.Open(_path); Database.Migrate(_c);
        new SqliteCommand("INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES('a','e@x','alex','u','ACTIVE',0,0)", _c).ExecuteNonQuery();
        _q = new OperationRepository(_c); _items = new ItemRepository(_c, "a"); _root = _items.InsertRoot("ROOT", "alex");
    }
    public void Dispose() { _c.Dispose(); SqliteConnection.ClearAllPools(); foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(f); }

    private long Item(string id, string name, long? parent = null, bool folder = false) =>
        _items.Insert(ItemRow.New("a", id, parent ?? _root, name, folder, folder ? "application/vnd.google-apps.folder" : "text/plain") with { ParentItemId = parent ?? _root });
    private static JsonObject P(string k, string v) => new() { [k] = v };

    [Fact] public void Enqueue_then_claim_marks_running_and_recovery_resets_it()
    {
        var i = Item("1", "a");
        var op = _q.Enqueue("a", OpKind.Trash, i, new JsonObject { ["driveId"] = "1" });
        var got = _q.Claim("a", DateTimeOffset.UtcNow, false, true)!;
        Assert.Equal(op, got.OpId); Assert.Equal(OpState.Running, _q.Get(op)!.State);
        Assert.Null(_q.Claim("a", DateTimeOffset.UtcNow, false, true));
        Assert.Equal(1, _q.RecoverRunning());
        Assert.Equal(OpState.Pending, _q.Get(op)!.State);
    }

    [Fact] public void Renames_merge_into_one_row_with_final_values()
    {
        var i = Item("1", "a");
        var a = _q.Enqueue("a", OpKind.Rename, i, P("newName", "b"));
        var b = _q.Enqueue("a", OpKind.Rename, i, P("newName", "c"));
        Assert.Equal(a, b);
        Assert.Single(_q.Live("a"));
        Assert.Contains("\"c\"", _q.Get(a)!.Payload);
    }

    [Fact] public void Create_then_trash_cancels_both_and_returns_zero()
    {
        var i = Item("1", "a");
        _q.Enqueue("a", OpKind.UploadNew, i, P("name", "a"));
        Assert.Equal(0, _q.Enqueue("a", OpKind.Trash, i, P("driveId", "x")));
        Assert.Empty(_q.Live("a"));
    }

    [Fact] public void Folder_trash_cancels_descendant_trash_ops()
    {
        var d = Item("d", "d", folder: true); var f1 = Item("f1", "x", d); var f2 = Item("f2", "y", d);
        _q.Enqueue("a", OpKind.Trash, f1, P("driveId", "f1")); _q.Enqueue("a", OpKind.Trash, f2, P("driveId", "f2"));
        _q.Enqueue("a", OpKind.Trash, d, P("driveId", "d"));
        var live = _q.Live("a");
        Assert.Single(live); Assert.Equal(d, live[0].ItemId);
    }

    [Fact] public void Dependent_op_waits_until_parent_op_done_and_metadata_precedes_uploads()
    {
        var d = Item("d", "d", folder: true); var f = Item("f", "x", d);
        var mk = _q.Enqueue("a", OpKind.CreateFolder, d, P("name", "d"));
        var up = _q.Enqueue("a", OpKind.UploadNew, f, P("name", "x"), dependsOn: mk);
        Assert.Null(_q.Claim("a", DateTimeOffset.UtcNow, false, false));              // upload worker: blocked by dependency
        Assert.Equal(mk, _q.Claim("a", DateTimeOffset.UtcNow, false, true)!.OpId);
        _q.SetState(mk, OpState.Done);
        Assert.Equal(up, _q.Claim("a", DateTimeOffset.UtcNow, false, false)!.OpId);
    }

    [Fact] public void Wait_retry_respects_next_attempt_and_paused_account_gets_nothing()
    {
        var i = Item("1", "a");
        var op = _q.Enqueue("a", OpKind.Trash, i, P("driveId", "1"));
        var now = DateTimeOffset.UtcNow;
        _q.SetState(op, OpState.WaitRetry, "429", now.AddSeconds(30), bumpAttempt: true);
        Assert.Null(_q.Claim("a", now, false, true));
        Assert.Null(_q.Claim("a", now.AddMinutes(1), true, true));
        Assert.NotNull(_q.Claim("a", now.AddMinutes(1), false, true));
        Assert.Equal(1, _q.Get(op)!.Attempts);
    }

    [Fact] public void Upload_session_and_offset_survive_a_restart_of_the_repository()
    {
        var i = Item("1", "a");
        var op = _q.Enqueue("a", OpKind.UploadNew, i, P("name", "a"));
        _q.SetUploadSession(op, "https://x/session", 64, 1000);
        _q.SetProgress(op, 128);
        var again = new OperationRepository(_c).Get(op)!;
        Assert.Equal("https://x/session", again.UploadSessionUri); Assert.Equal(128, again.UploadOffset);
    }

    [Fact] public void Blocked_ops_resume_after_unblock() 
    {
        var i = Item("1", "a");
        var op = _q.Enqueue("a", OpKind.UploadNew, i, P("name", "a"));
        _q.SetState(op, OpState.Blocked, "full");
        Assert.Null(_q.Claim("a", DateTimeOffset.UtcNow, false, false));
        _q.UnblockAccount("a");
        Assert.NotNull(_q.Claim("a", DateTimeOffset.UtcNow, false, false));
    }
}

public sealed class GuardRepositoryTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"cv-{Guid.NewGuid():N}.db");
    private readonly SqliteConnection _c; private readonly OperationRepository _ops;
    public GuardRepositoryTests()
    {
        _c = Database.Open(_path); Database.Migrate(_c);
        foreach (var a in new[] { "a", "b" }) new SqliteCommand($"INSERT INTO accounts(account_id,email,label,google_user_id,state,created_at,updated_at) VALUES('{a}','{a}@x','{a}','u{a}','ACTIVE',0,0)", _c).ExecuteNonQuery();
        _ops = new OperationRepository(_c);
    }
    public void Dispose() { _c.Dispose(); SqliteConnection.ClearAllPools(); foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(f); }

    [Fact] public void LinkGuards_attaches_only_unlinked_guarded_trash_ops()
    {
        var guarded = _ops.Enqueue("a", OpKind.Trash, 1, new JsonObject { ["driveId"] = "x", ["moveGuard"] = true, ["guardItemId"] = 50 });
        var other = _ops.Enqueue("a", OpKind.Trash, 2, new JsonObject { ["driveId"] = "y", ["guardItemId"] = 51 });
        var up = _ops.Enqueue("b", OpKind.UploadNew, 50, new JsonObject { ["itemId"] = 50 });
        Assert.Equal(1, _ops.LinkGuards(50, up));
        Assert.Equal(up, _ops.Get(guarded)!.DependsOn); Assert.Null(_ops.Get(other)!.DependsOn);
        Assert.Equal(0, _ops.LinkGuards(50, up));                                     // already linked
    }

    [Fact] public void Broken_dependencies_lists_ops_whose_dependency_failed_or_was_cancelled()
    {
        var up = _ops.Enqueue("b", OpKind.UploadNew, 50, new JsonObject());
        var trash = _ops.Enqueue("a", OpKind.Trash, 1, new JsonObject { ["moveGuard"] = true }, dependsOn: up);
        Assert.Empty(_ops.BrokenDependencies("a"));
        _ops.SetState(up, OpState.Failed, "boom");
        var broken = Assert.Single(_ops.BrokenDependencies("a"));
        Assert.Equal(trash, broken.Op.OpId); Assert.Equal(OpState.Failed, broken.DependencyState);
        Assert.Empty(_ops.BrokenDependencies("b"));
    }

    [Fact] public void Latest_upload_reports_the_newest_upload_op()
    {
        Assert.Null(_ops.LatestUpload(7));
        var first = _ops.Enqueue("a", OpKind.UploadNew, 7, new JsonObject()); _ops.SetState(first, OpState.Done);
        Assert.Equal((first, OpState.Done), _ops.LatestUpload(7));
    }
}
