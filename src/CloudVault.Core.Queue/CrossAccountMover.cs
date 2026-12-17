using System.Text.Json.Nodes;
using CloudVault.Core.Data;
using CloudVault.Core.Domain.Naming;
using CloudVault.Core.Domain.Queue;
using Microsoft.Data.Sqlite;

namespace CloudVault.Core.Queue;

public sealed record MovePlan(int Files, int Folders, long Bytes, int Skipped, IReadOnlyList<string> SkippedNames);

/// <summary>
/// "Move to account…" (spec 16.2): turns a selection into queue work. Each file becomes an XACCOUNT_COPY op in its own account
/// (download, verify, hand to the target account's upload queue); a folder is recreated in the target and trashed in the source only
/// after every file inside it was copied and uploaded. Nothing is ever trashed before its copy is safe on Google.
/// </summary>
public sealed class CrossAccountMover(SqliteConnection c, Func<string, long> accountFree)
{
    private readonly ItemRepository _items = new(c, "");
    private readonly OperationRepository _ops = new(c);

    public MovePlan Plan(IReadOnlyList<long> sourceItemIds, long targetParentItemId, bool deleteSource)
    {
        var target = _items.GetById(targetParentItemId) ?? throw new InvalidOperationException("The destination folder does not exist.");
        if (!target.IsFolder) throw new InvalidOperationException("The destination must be a folder.");
        var skipped = new List<string>(); long bytes = 0; int files = 0, folders = 0;

        // pass 1: validate and size, before anything is queued
        foreach (var id in sourceItemIds)
        {
            var it = _items.GetById(id) ?? throw new InvalidOperationException("An item no longer exists.");
            if (it.AccountId == target.AccountId) throw new InvalidOperationException($"'{it.WinName}' is already in that account. Move it inside the drive in Explorer instead.");
            if (it.ParentItemId is null) throw new InvalidOperationException("An account's top folder cannot be moved.");
            Measure(it, ref bytes, ref files, ref folders, skipped);
        }
        var free = accountFree(target.AccountId);
        if (bytes > free) throw new InvalidOperationException($"The destination account has {free / 1e9:0.0} GB free but {bytes / 1e9:0.0} GB is being moved.");

        // pass 2: queue everything atomically
        using var tx = c.BeginTransaction();
        foreach (var id in sourceItemIds)
        {
            var it = _items.GetById(id)!;
            if (it.IsFolder)
            {
                var after = new List<long>();
                var complete = BuildFolder(it, target, after);
                if (deleteSource && complete)                                // a folder with unsent or non-copyable files inside stays; trashing it would hide them
                    _ops.Enqueue(it.AccountId, OpKind.Trash, it.ItemId, new JsonObject { ["driveId"] = it.DriveId, ["moveGuard"] = true, ["after"] = new JsonArray(after.Select(x => (JsonNode)x).ToArray()) });
            }
            else if (Movable(it)) QueueFile(it, target.ItemId, deleteSource);
        }
        tx.Commit();
        return new MovePlan(files, folders, bytes, skipped.Count, skipped);
    }

    private static bool Movable(ItemRow it) => !it.IsFolder && it.Kind == "FILE" && it.DriveId is not null && !it.Trashed;

    private void Measure(ItemRow it, ref long bytes, ref int files, ref int folders, List<string> skipped)
    {
        if (it.IsFolder)
        {
            folders++;
            foreach (var ch in AllChildren(it.ItemId)) Measure(ch, ref bytes, ref files, ref folders, skipped);
        }
        else if (Movable(it)) { files++; bytes += it.Size; }
        else skipped.Add(it.WinName);                                            // Google Docs, shortcuts and unsent local files cannot be copied as plain files
    }

    private List<ItemRow> AllChildren(long folderId)
    {
        var list = new List<ItemRow>(); string? after = null;
        while (true) { var page = _items.Children(folderId, after, 500); if (page.Count == 0) break; list.AddRange(page); after = NameMapper.Key(page[^1].WinName); if (page.Count < 500) break; }
        return list;
    }

    /// <returns>false when something inside could not be copied (so the source folder must be kept)</returns>
    private bool BuildFolder(ItemRow folder, ItemRow targetParent, List<long> after)
    {
        var id = _items.InsertLocal(targetParent.AccountId, targetParent.ItemId, UniqueFolderName(targetParent.ItemId, folder.WinName), true, "application/vnd.google-apps.folder");
        var create = _ops.Enqueue(targetParent.AccountId, OpKind.CreateFolder, id, new JsonObject { ["itemId"] = id }, dependsOn: _ops.LiveCreateOpFor(targetParent.AccountId, targetParent.ItemId));
        if (create > 0) after.Add(create);
        var created = _items.GetById(id)!;
        var complete = true;
        foreach (var ch in AllChildren(folder.ItemId))
        {
            if (ch.IsFolder) complete &= BuildFolder(ch, created, after);
            else if (Movable(ch)) after.Add(QueueFile(ch, created.ItemId, deleteSource: false));   // the top folder's own trash covers its contents
            else complete = false;
        }
        return complete;
    }

    private string UniqueFolderName(long parentId, string wanted)
    {
        if (_items.Lookup(parentId, wanted) is null) return wanted;
        for (var i = 2; ; i++) { var n = $"{wanted} ({i})"; if (_items.Lookup(parentId, n) is null) return n; }
    }

    private long QueueFile(ItemRow it, long dstParentItemId, bool deleteSource) =>
        _ops.Enqueue(it.AccountId, OpKind.XAccountCopy, it.ItemId, new JsonObject { ["itemId"] = it.ItemId, ["dstParentItemId"] = dstParentItemId, ["deleteSource"] = deleteSource, ["size"] = it.Size });
}
