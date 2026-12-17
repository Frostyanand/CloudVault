namespace CloudVault.Core.Domain.Queue;

public enum OpKind { CreateFolder, UploadNew, UploadUpdate, Rename, Move, Trash, Untrash, XAccountCopy }
public enum OpState { Pending, Running, WaitRetry, WaitBudget, Blocked, Done, Failed, Cancelled }

public sealed record QueueOp(
    long OpId, OpKind Kind, long ItemId, OpState State,
    DateTimeOffset? NextAttempt = null, long? DependsOn = null,
    string? NewName = null, long? NewParentItemId = null)
{
    public bool NotStarted => State is OpState.Pending or OpState.WaitRetry or OpState.WaitBudget or OpState.Blocked;
    public bool IsMetadata => Kind is not (OpKind.UploadNew or OpKind.UploadUpdate or OpKind.XAccountCopy);
}

/// <param name="Cancel">existing ops to cancel</param>
/// <param name="Updated">an existing op rewritten with merged values (do not enqueue incoming)</param>
/// <param name="Enqueue">whether the incoming op is added</param>
public sealed record CoalesceResult(IReadOnlyList<long> Cancel, QueueOp? Updated, bool Enqueue);

/// <summary>Spec 15.3. <paramref name="isDescendant"/>(a, b) = item a is inside folder b.</summary>
public static class QueueCoalescer
{
    public static CoalesceResult Coalesce(IReadOnlyList<QueueOp> pending, QueueOp incoming, Func<long, long, bool> isDescendant)
    {
        var cancel = new List<long>();
        var sameItem = pending.Where(p => p.ItemId == incoming.ItemId && p.NotStarted).ToList();

        switch (incoming.Kind)
        {
            case OpKind.Rename or OpKind.Move:
                var prev = sameItem.LastOrDefault(p => p.Kind is OpKind.Rename or OpKind.Move);
                if (prev is not null)
                {
                    var merged = prev with
                    {
                        Kind = prev.Kind == OpKind.Move || incoming.Kind == OpKind.Move ? OpKind.Move : OpKind.Rename,
                        NewName = incoming.NewName ?? prev.NewName,
                        NewParentItemId = incoming.NewParentItemId ?? prev.NewParentItemId,
                    };
                    return new CoalesceResult(cancel, merged, false);
                }
                break;

            case OpKind.Trash:
                var create = sameItem.FirstOrDefault(p => p.Kind is OpKind.CreateFolder or OpKind.UploadNew);
                if (create is not null)
                {
                    // never reached Drive: cancel the create, its queued follow-ups, and skip the trash
                    cancel.AddRange(sameItem.Select(p => p.OpId));
                    return new CoalesceResult(cancel, null, false);
                }
                // an ancestor folder is already queued for trash: Drive trashes the contents with it
                if (pending.Any(p => p.Kind == OpKind.Trash && p.NotStarted && p.ItemId != incoming.ItemId && isDescendant(incoming.ItemId, p.ItemId)))
                    return new CoalesceResult(cancel, null, false);
                // descendants already queued for trash are redundant
                cancel.AddRange(pending.Where(p => p.Kind == OpKind.Trash && p.NotStarted && isDescendant(p.ItemId, incoming.ItemId)).Select(p => p.OpId));
                cancel.AddRange(sameItem.Where(p => p.Kind is OpKind.Rename or OpKind.Move or OpKind.UploadUpdate).Select(p => p.OpId));
                break;

            case OpKind.UploadUpdate:
                cancel.AddRange(sameItem.Where(p => p.Kind == OpKind.UploadUpdate).Select(p => p.OpId));
                break;
        }
        return new CoalesceResult(cancel, null, true);
    }
}

/// <summary>Spec 15.2 worker selection.</summary>
public static class QueueScheduler
{
    /// <param name="ops">all non-terminal ops of one account, any order</param>
    /// <param name="metadataWorker">true = metadata worker (never takes uploads)</param>
    public static QueueOp? PickNext(IReadOnlyList<QueueOp> ops, DateTimeOffset now, bool accountPaused, bool metadataWorker, Func<long, OpState?> stateOf)
    {
        if (accountPaused) return null;
        var firstLivePerItem = ops.Where(o => o.State != OpState.Done && o.State != OpState.Cancelled && o.State != OpState.Failed)
            .GroupBy(o => o.ItemId).ToDictionary(g => g.Key, g => g.Min(o => o.OpId));
        return ops
            .Where(o => o.State is OpState.Pending or OpState.WaitRetry or OpState.WaitBudget or OpState.Blocked
                        ? o.State is OpState.Pending or OpState.WaitRetry or OpState.WaitBudget
                        : false)
            .Where(o => o.NextAttempt is null || o.NextAttempt <= now)
            .Where(o => o.IsMetadata == metadataWorker)
            .Where(o => o.DependsOn is null || stateOf(o.DependsOn.Value) == OpState.Done)
            .Where(o => firstLivePerItem[o.ItemId] == o.OpId)   // strict creation order per item
            .OrderBy(o => o.OpId)
            .FirstOrDefault();
    }
}
