namespace CloudVault.Core.Domain.SafeSave;

/// <summary>A held remote op (rename-away or delete) for a synced item, waiting to see whether the name is re-used.</summary>
public sealed record Tombstone(long ItemId, string DriveId, long FolderId, string NameKey, DateTimeOffset Expires);

/// <summary>Move drive_id/revision/md5 from <see cref="FromItemId"/> to the item that took the name.</summary>
public sealed record Transfer(long FromItemId, string DriveId);

/// <summary>Spec 14.2. Pure logic with an injected clock; the filesystem layer applies the results.</summary>
public sealed class SafeSaveDetector(TimeSpan window, Func<DateTimeOffset> clock)
{
    private readonly Dictionary<(long Folder, string Key), Tombstone> _held = new();

    public int HeldCount => _held.Count;

    /// <summary>
    /// A synced item was renamed away from <paramref name="nameKey"/> or deleted. Returns true when the remote op must be held;
    /// false when the item has no drive_id (nothing to hold). <paramref name="superseded"/> is a previous tombstone for the
    /// same name that must now be released (its remote op enqueued normally).
    /// </summary>
    public bool Hold(long itemId, string? driveId, long folderId, string nameKey, out Tombstone? superseded)
    {
        superseded = null;
        if (driveId is null) return false;
        var k = (folderId, nameKey);
        if (_held.Remove(k, out var old)) superseded = old;
        _held[k] = new Tombstone(itemId, driveId, folderId, nameKey, clock() + window);
        return true;
    }

    /// <summary>An item now has <paramref name="nameKey"/> in <paramref name="folderId"/> (create or rename onto it).</summary>
    public Transfer? OnNameTaken(long newItemId, long folderId, string nameKey)
    {
        var k = (folderId, nameKey);
        if (!_held.TryGetValue(k, out var t)) return null;
        _held.Remove(k);
        if (t.Expires <= clock() || t.ItemId == newItemId) return t.ItemId == newItemId ? null : null;
        return new Transfer(t.ItemId, t.DriveId);
    }

    /// <summary>Rename(Y -> N, ReplaceIfExists) where synced item X holds N: immediate transfer, no hold window.</summary>
    public static Transfer? DirectReplace(long targetItemId, string? targetDriveId) =>
        targetDriveId is null ? null : new Transfer(targetItemId, targetDriveId);

    /// <summary>Tombstones whose window passed with no transfer: enqueue their held rename/trash normally.</summary>
    public IReadOnlyList<Tombstone> TakeExpired()
    {
        var now = clock();
        var expired = _held.Values.Where(t => t.Expires <= now).ToList();
        foreach (var t in expired) _held.Remove((t.FolderId, t.NameKey));
        return expired;
    }
}

/// <summary>
/// Local-only items (temp files, safe-save leftovers) that become real uploads if they survive
/// <c>orphanTempSeconds</c> after their last handle closed without being renamed/deleted (14.2 step 4, 14.3).
/// </summary>
public sealed class LocalOnlyTracker(TimeSpan survive, Func<DateTimeOffset> clock)
{
    private readonly Dictionary<long, DateTimeOffset?> _items = new();

    public void Track(long itemId, bool handleOpen) => _items[itemId] = handleOpen ? null : clock();
    public void HandleOpened(long itemId) { if (_items.ContainsKey(itemId)) _items[itemId] = null; }
    public void HandleClosedLast(long itemId) { if (_items.ContainsKey(itemId)) _items[itemId] = clock(); }
    /// <summary>Deleted, or renamed to a normal name (then it is handled as a regular file).</summary>
    public void Forget(long itemId) => _items.Remove(itemId);
    public bool IsTracked(long itemId) => _items.ContainsKey(itemId);

    public IReadOnlyList<long> TakeDue()
    {
        var now = clock();
        var due = _items.Where(kv => kv.Value is { } t && t + survive <= now).Select(kv => kv.Key).ToList();
        foreach (var id in due) _items.Remove(id);
        return due;
    }
}
