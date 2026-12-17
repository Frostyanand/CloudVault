using System.Text.Json.Nodes;
using CloudVault.Core.Data;
using CloudVault.Core.Domain.Queue;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core.Queue;

/// <summary>
/// An op whose dependency failed can never run. Guarded deletes (spec 16.2) are cancelled and the file comes back; everything else fails with a reason.
/// Without this an op waits forever behind a dead dependency.
/// </summary>
public sealed class DependencyResolver(SqliteConnection c)
{
    private readonly OperationRepository _ops = new(c);
    private readonly ItemRepository _items = new(c, "");

    /// <returns>user-facing notices (title, body) for things that were stopped to protect data</returns>
    public List<(string Title, string Body)> Resolve(string accountId)
    {
        var notices = new List<(string, string)>();
        foreach (var (op, dep) in _ops.BrokenDependencies(accountId))
        {
            var guarded = JsonNode.Parse(op.Payload)?["moveGuard"] is not null;
            if (guarded)
            {
                _ops.SetState(op.OpId, OpState.Cancelled, "the copy in the other account did not finish");
                var name = _items.GetById(op.ItemId)?.WinName ?? "a file";
                var back = _items.Unhide(op.ItemId);
                _ops.WriteHistory(op.OpId);
                notices.Add(("Move did not finish", back ? $"'{name}' was kept because copying it to the other account failed." : $"Copying '{name}' to the other account failed. The original is in Drive's Trash; restore it from the Trash page."));
            }
            else
            {
                _ops.SetState(op.OpId, OpState.Failed, "a step this depended on failed");
                _ops.WriteHistory(op.OpId);
            }
        }
        return notices;
    }
}
