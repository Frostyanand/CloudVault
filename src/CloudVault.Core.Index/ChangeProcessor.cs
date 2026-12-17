using CloudVault.Core.Google;
namespace CloudVault.Core.Index;

public sealed record IndexedItem(long ItemId, string DriveId, string? ParentDriveId, string Name, bool IsFolder, long? Version, string? HeadRevisionId, bool Trashed, string LocalState = "SYNCED");

public enum ConflictReason { RemoteChanged, RemoteDeleted }

/// <summary>Per-account view of the index used by the change processor. Implementations run inside one transaction per page.</summary>
public interface IIndexStore
{
    string RootDriveId { get; }
    IndexedItem? GetByDriveId(string driveId);
    long Insert(DriveFile file);
    /// <param name="keepLocalNameAndParent">a local rename/move is still queued: local wins, so keep the local name and folder</param>
    void Update(long itemId, DriveFile file, bool keepLocalNameAndParent = false);
    bool HasPendingMetadataOp(long itemId);
    /// <summary>Drive ids of every live (not trashed, uploaded) item, for full reconcile.</summary>
    HashSet<string> LiveDriveIds();
    void SetTrashed(long itemId);
    bool HasDirtyLocalFile(long itemId);
    bool IsPinned(long itemId);
    void RecordConflict(long itemId, ConflictReason reason);
    /// <summary>Delete the cache file entry for the item (caller defers file removal until no handle uses it).</summary>
    void DropCache(long itemId);
    void QueueRedownload(long itemId);
}

public sealed class ChangeResult
{
    /// <summary>Drive ids of folders whose child list changed: re-run the name mapper and notify Explorer.</summary>
    public HashSet<string> AffectedFolders { get; } = [];
    public int Applied { get; set; }
    public int SkippedEchoes { get; set; }
    public List<(string DriveId, ConflictReason Reason)> Conflicts { get; } = [];
}

/// <summary>Spec 10.3.</summary>
public sealed class ChangeProcessor(IIndexStore store, IDriveGateway gateway)
{
    private const int MaxWalk = 20;

    public async Task<ChangeResult> ApplyPageAsync(ChangePage page, CancellationToken ct)
    {
        var r = new ChangeResult();
        var ordered = page.Changes.Where(c => c.File?.IsFolder == true).Concat(page.Changes.Where(c => c.File?.IsFolder != true));  // folders first
        foreach (var c in ordered)
        {
            ct.ThrowIfCancellationRequested();
            await ApplyOneAsync(c, r, ct).ConfigureAwait(false);
        }
        return r;
    }

    private async Task ApplyOneAsync(ChangeItem c, ChangeResult r, CancellationToken ct)
    {
        var existing = store.GetByDriveId(c.FileId);

        // 1. removed or trashed
        if (c.Removed || c.File is null || c.File.Trashed)
        {
            if (existing is not null && !existing.Trashed) Remove(existing, r);
            return;
        }

        var file = c.File;
        var parent = file.Parents.FirstOrDefault();

        if (existing is null)
        {
            // 2/3. new item: make sure its parent chain reaches the root
            if (parent is null || !await EnsureParentChainAsync(parent, r, ct).ConfigureAwait(false)) return;   // outside My Drive
            store.Insert(file);
            r.AffectedFolders.Add(parent);
            r.Applied++;
            return;
        }

        if (existing.LocalState == "LOCAL_DELETED") return;                    // deleted here; the queued TRASH will catch Drive up

        // 4. echo of our own write
        if (file.Version is { } v && existing.Version is { } ev && v <= ev) { r.SkippedEchoes++; return; }

        // moved outside My Drive?
        if (parent is null || !await EnsureParentChainAsync(parent, r, ct).ConfigureAwait(false))
        {
            Remove(existing, r);
            return;
        }

        if (existing.ParentDriveId is { } oldParent) r.AffectedFolders.Add(oldParent);
        r.AffectedFolders.Add(parent);

        // 5. content revision changed
        if (existing.HeadRevisionId != file.HeadRevisionId && !file.IsFolder)
        {
            if (store.HasDirtyLocalFile(existing.ItemId))
            {
                store.RecordConflict(existing.ItemId, ConflictReason.RemoteChanged);
                r.Conflicts.Add((c.FileId, ConflictReason.RemoteChanged));
            }
            else
            {
                store.DropCache(existing.ItemId);
                if (store.IsPinned(existing.ItemId)) store.QueueRedownload(existing.ItemId);
            }
        }
        store.Update(existing.ItemId, file, store.HasPendingMetadataOp(existing.ItemId));
        r.Applied++;
    }

    private void Remove(IndexedItem item, ChangeResult r)
    {
        if (store.HasDirtyLocalFile(item.ItemId))
        {
            store.RecordConflict(item.ItemId, ConflictReason.RemoteDeleted);   // local content is kept and re-uploaded by the conflict flow
            r.Conflicts.Add((item.DriveId, ConflictReason.RemoteDeleted));
        }
        store.SetTrashed(item.ItemId);
        store.DropCache(item.ItemId);
        if (item.ParentDriveId is { } p) r.AffectedFolders.Add(p);
        r.Applied++;
    }

    /// <summary>True when <paramref name="parentId"/> is (or can be added as) a folder under the root. Walks up at most 20 levels.</summary>
    private async Task<bool> EnsureParentChainAsync(string parentId, ChangeResult r, CancellationToken ct)
    {
        var chain = new List<DriveFile>();
        var cur = parentId;
        for (var i = 0; i <= MaxWalk; i++)
        {
            if (cur == store.RootDriveId || store.GetByDriveId(cur) is { Trashed: false }) break;
            if (i == MaxWalk) return false;
            DriveFile f;
            try { f = await gateway.GetFileAsync(cur, ct).ConfigureAwait(false); }
            catch (DriveException e) when (e.Status is 404 or 403) { return false; }
            if (f.Trashed) return false;
            chain.Add(f);
            var next = f.Parents.FirstOrDefault();
            if (next is null) return false;                       // reached a top that is not our root
            cur = next;
        }
        for (var i = chain.Count - 1; i >= 0; i--)                // insert top-down
        {
            store.Insert(chain[i]);
            var p = chain[i].Parents.FirstOrDefault();
            if (p is not null) r.AffectedFolders.Add(p);
        }
        return true;
    }
}
