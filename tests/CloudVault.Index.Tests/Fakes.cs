using CloudVault.Core.Google;
using CloudVault.Core.Index;
namespace CloudVault.Index.Tests;

public static class F
{
    public static DriveFile File(string id, string name, string? parent, long version = 1, string rev = "r1", bool folder = false, bool trashed = false) =>
        new(id, name, folder ? "application/vnd.google-apps.folder" : "text/plain", parent is null ? [] : [parent],
            10, "md5", rev, version, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, trashed, null, null, true, true, null);
    public static DriveFile Folder(string id, string name, string? parent, long version = 1) => File(id, name, parent, version, "", true);
}

/// <summary>In-memory Drive: files, paging, a call log for ordering assertions.</summary>
public sealed class FakeDrive : IDriveGateway
{
    public Dictionary<string, DriveFile> Files = new();
    public List<string> Calls = [];
    public int PageSize = 2;
    public string StartToken = "tok-1";

    public bool Fail;
    public Task<DriveFile> GetFileAsync(string id, CancellationToken ct)
    {
        Calls.Add($"get:{id}");
        if (Fail) throw new InvalidOperationException("injected");
        return Files.TryGetValue(id, out var f) ? Task.FromResult(f)
            : throw new DriveException(CloudVault.Core.Domain.Google.RetryAction.NoRetryPollChanges, 404, "notFound", "nf");
    }
    public Task<string> GetStartPageTokenAsync(CancellationToken ct) { Calls.Add("startToken"); return Task.FromResult(StartToken); }
    public Task<FilePage> ListAllFilesAsync(string? pageToken, CancellationToken ct)
    {
        Calls.Add($"list:{pageToken ?? "first"}");
        var skip = pageToken is null ? 0 : int.Parse(pageToken);
        var all = Files.Values.Where(f => !f.Trashed).ToList();
        var page = all.Skip(skip).Take(PageSize).ToList();
        var next = skip + PageSize < all.Count ? (skip + PageSize).ToString() : null;
        return Task.FromResult(new FilePage(page, next));
    }
    public Task<AboutInfo> GetAboutAsync(CancellationToken ct) => throw new NotImplementedException();
    public Dictionary<string, ChangePage> ChangePages = new();
    public HashSet<string> BadTokens = [];
    public int ChangeCalls;
    public Task<ChangePage> ListChangesAsync(string t, CancellationToken ct)
    {
        ChangeCalls++; Calls.Add("changes:" + t);
        if (BadTokens.Contains(t)) throw new DriveException(CloudVault.Core.Domain.Google.RetryAction.NoRetryFail, 400, "invalid", "bad token");
        return Task.FromResult(ChangePages.TryGetValue(t, out var p) ? p : new ChangePage([], null, t));
    }
    public Task<DriveFile> CreateFolderAsync(string p, string n, string k, CancellationToken ct) => throw new NotImplementedException();
    public Task<DriveFile> UpdateMetadataAsync(string i, MetadataPatch p, CancellationToken ct) => throw new NotImplementedException();
    public Task<Stream> OpenRangeAsync(string i, long o, long? l, CancellationToken ct) => throw new NotImplementedException();
    public Task<Uri> StartResumableUploadAsync(UploadTarget t, long s, CancellationToken ct) => throw new NotImplementedException();
    public Task<UploadProgress> UploadChunkAsync(Uri s, Stream d, long o, long z, CancellationToken ct) => throw new NotImplementedException();
    public Task<long?> QueryUploadOffsetAsync(Uri s, long z, CancellationToken ct) => throw new NotImplementedException();
    public Task<IReadOnlyList<DriveFile>> FindByAppPropertyAsync(string k, string v, CancellationToken ct) => throw new NotImplementedException();
}

public sealed class MemoryIndex : IIndexStore
{
    public string RootDriveId => "ROOT";
    public Dictionary<string, (long Id, DriveFile File, bool Trashed)> Items = new();
    public HashSet<string> Dirty = [], Pinned = [];
    public List<(string, ConflictReason)> Conflicts = [];
    public List<string> CacheDropped = [], Redownload = [];
    private long _next = 1;

    public IndexedItem? GetByDriveId(string id) => Items.TryGetValue(id, out var x)
        ? new IndexedItem(x.Id, id, x.File.Parents.FirstOrDefault(), x.File.Name, x.File.IsFolder, x.File.Version, x.File.HeadRevisionId, x.Trashed) : null;
    public long Insert(DriveFile f) { var id = _next++; Items[f.Id] = (id, f, false); return id; }
    public bool PendingMeta; public void Update(long id, DriveFile f, bool keep = false) { var k = Items.First(i => i.Value.Id == id).Key; Items[k] = (id, f, false); }
    public bool HasPendingMetadataOp(long id) => PendingMeta;
    public HashSet<string> LiveDriveIds() => Items.Where(i => !i.Value.Trashed).Select(i => i.Key).ToHashSet();
    public void SetTrashed(long id) { var k = Items.First(i => i.Value.Id == id).Key; Items[k] = Items[k] with { Trashed = true }; }
    private string Key(long id) => Items.First(i => i.Value.Id == id).Key;
    public bool HasDirtyLocalFile(long id) => Dirty.Contains(Key(id));
    public bool IsPinned(long id) => Pinned.Contains(Key(id));
    public void RecordConflict(long id, ConflictReason r) => Conflicts.Add((Key(id), r));
    public void DropCache(long id) => CacheDropped.Add(Key(id));
    public void QueueRedownload(long id) => Redownload.Add(Key(id));
}

public sealed class MemoryCrawl : ICrawlStore
{
    public string? PageToken { get; set; }
    public string? CrawlNextPage { get; set; }
    public string CrawlState { get; set; } = "NONE";
    public Dictionary<string, DriveFile> Buffer = new();
    public List<DriveFile>? Committed;
    public void AppendPage(IReadOnlyList<DriveFile> files, string? next) { foreach (var f in files) Buffer[f.Id] = f; CrawlNextPage = next; }
    public IEnumerable<DriveFile> ReadBuffer() => Buffer.Values;
    public void CommitTree(IReadOnlyList<DriveFile> items) { Committed = items.ToList(); Buffer.Clear(); CrawlState = "DONE"; }
}
