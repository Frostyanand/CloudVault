using CloudVault.Core.Domain.Queue;
using Xunit;
namespace CloudVault.Domain.Tests;

public class QueueTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private static QueueOp Op(long id, OpKind k, long item, OpState s = OpState.Pending, string? name = null, long? parent = null, long? dep = null) =>
        new(id, k, item, s, null, dep, name, parent);
    private static bool None(long a, long b) => false;

    [Fact]
    public void Two_renames_merge_to_final_value()
    {
        var r = QueueCoalescer.Coalesce([Op(1, OpKind.Rename, 5, name: "b")], Op(2, OpKind.Rename, 5, name: "c"), None);
        Assert.False(r.Enqueue);
        Assert.Equal("c", r.Updated!.NewName);
        Assert.Equal(1, r.Updated.OpId);
    }

    [Fact]
    public void Rename_then_move_becomes_move_keeping_both_values()
    {
        var r = QueueCoalescer.Coalesce([Op(1, OpKind.Rename, 5, name: "b")], Op(2, OpKind.Move, 5, parent: 9), None);
        Assert.Equal(OpKind.Move, r.Updated!.Kind);
        Assert.Equal("b", r.Updated.NewName);
        Assert.Equal(9, r.Updated.NewParentItemId);
    }

    [Fact]
    public void Running_rename_is_not_merged()
    {
        var r = QueueCoalescer.Coalesce([Op(1, OpKind.Rename, 5, OpState.Running, "b")], Op(2, OpKind.Rename, 5, name: "c"), None);
        Assert.True(r.Enqueue);
    }

    [Fact]
    public void Create_then_trash_cancels_both()
    {
        var r = QueueCoalescer.Coalesce([Op(1, OpKind.UploadNew, 5)], Op(2, OpKind.Trash, 5), None);
        Assert.False(r.Enqueue);
        Assert.Equal([1L], r.Cancel);
    }

    [Fact]
    public void Folder_trash_cancels_pending_descendant_trashes()
    {
        // item 10 and 11 are inside folder 1
        bool Desc(long a, long b) => b == 1 && a is 10 or 11;
        var r = QueueCoalescer.Coalesce([Op(1, OpKind.Trash, 10), Op(2, OpKind.Trash, 11), Op(3, OpKind.Trash, 99)], Op(4, OpKind.Trash, 1), Desc);
        Assert.True(r.Enqueue);
        Assert.Equal([1L, 2L], r.Cancel.Order());
    }

    [Fact]
    public void Child_trash_after_parent_trash_is_dropped()
    {
        bool Desc(long a, long b) => a == 10 && b == 1;
        var r = QueueCoalescer.Coalesce([Op(1, OpKind.Trash, 1)], Op(2, OpKind.Trash, 10), Desc);
        Assert.False(r.Enqueue);
    }

    [Fact]
    public void Newer_upload_update_replaces_pending_one()
    {
        var r = QueueCoalescer.Coalesce([Op(1, OpKind.UploadUpdate, 5)], Op(2, OpKind.UploadUpdate, 5), None);
        Assert.True(r.Enqueue);
        Assert.Equal([1L], r.Cancel);
    }

    [Fact]
    public void Scheduler_respects_item_order_dependency_pause_and_metadata_first()
    {
        var ops = new List<QueueOp>
        {
            Op(1, OpKind.UploadNew, 1),
            Op(2, OpKind.Rename, 1),             // must wait for op 1 (same item)
            Op(3, OpKind.UploadNew, 2, dep: 9),  // parent folder op 9 not done
            Op(4, OpKind.UploadNew, 3),
            Op(5, OpKind.Trash, 4),
        };
        OpState? St(long id) => id == 9 ? OpState.Pending : null;
        Assert.Equal(5, QueueScheduler.PickNext(ops, Now, false, true, St)!.OpId);
        Assert.Equal(1, QueueScheduler.PickNext(ops, Now, false, false, St)!.OpId);
        Assert.Null(QueueScheduler.PickNext(ops, Now, true, false, St));
        ops[0] = ops[0] with { State = OpState.Done };
        Assert.Equal(2, QueueScheduler.PickNext(ops, Now, false, true, St)!.OpId);
    }

    [Fact]
    public void Scheduler_honours_next_attempt()
    {
        var ops = new List<QueueOp> { Op(1, OpKind.Trash, 1, OpState.WaitRetry) with { NextAttempt = Now.AddSeconds(5) } };
        Assert.Null(QueueScheduler.PickNext(ops, Now, false, true, _ => null));
        Assert.NotNull(QueueScheduler.PickNext(ops, Now.AddSeconds(5), false, true, _ => null));
    }
}
